# SPDX-License-Identifier: MIT
"""Runs a plan's steps on this machine: which one next, with how much, what its end means, and what is kept of it.

Engine._runner() says what starts a step: the seal (seal.py) for what makes something, else run_step().
"""
import collections
import dataclasses
import datetime
import errno
import fcntl
import hashlib
import json
import math
import os
import queue
import select
import shutil
import signal
import stat
import subprocess
import sys
import threading
import time
import traceback

import formats
import graph as graphs
import keys
import shards
import slices
import store as stores
import supervise
from formats import PipeError, infra

HERE = os.path.dirname(os.path.abspath(__file__))
LAB_ENV = ("KILN_LAB_GAME",)   # where this machine has the game's server. It is in no key: a lab always runs, and its result names the game by its hash
OVERSELL = 1.25          # so many times the cores are promised at most
LEAST_GB, LEAST_CORES = 0.5, 0.5   # minimum reservations, capped at the step limit
AGE_S = 14 * 86400   # so long after a check was really run its green still answers for the same inputs
SAMPLE = 3           # of a hundred green checks that could be taken, so many run all the same, picked by the run's name
MORE_MEMORY = 1.5        # after a memory limit
INFRA_TRIES = 3
PATIENCE_S = 10          # so long smaller steps may pass one that does not fit; then what runs has to end for it
QUICK_S = 60             # a red build step that took no longer than this has its next try beside the others when some wait for it
GROWS_S = 30             # so long after its start a step's memory may not show yet in what the machine has free
RED_BEFORE = "red before with the same inputs"
NO_ANSWER_BEFORE = "no answer the first time"   # how the message of a lab begins that was played twice
NO_TEST = "ran no test"
LEFT_OUT = "left out"    # how the message of a check begins that is green and did not check everything
TAKEN = "from the store"   # the message of a step that did not run
GOING_S = 3              # after a step was ended by a signal from outside: so long the engine waits to hear whether it is to end too


# ---------------------------------------------------------------- one step

@dataclasses.dataclass
class View:
    """The folders a step may read. Every file in them is declared by the step; all of it is read only."""
    src: str       # its files of the repository, at their paths
    dep: str       # <step>/… : the outputs of each dependency
    inputs: str    # <name>/… : its files of each input folder


@dataclasses.dataclass
class Limits:
    cores: int              # its share: a promise, not enforced
    ram_gb: float           # enforced
    limit_s: float          # enforced
    env: dict               # the complete environment but for the PIPE_ paths, HOME and TMPDIR, which run_step sets for its own mounts
    caches: dict            # {name: folder}, writable
    log: str                # file that takes stdout and stderr, appended
    tmp: str                # empty folder for TMPDIR
    home: str               # empty folder for HOME
    report: str             # path for $PIPE_REPORT; the file does not exist yet
    stop: threading.Event   # set: end the step at once
    net: bool = False
    alive: str = ""         # a file to hold locked (flock, shared) while anything of the step may live: who takes over the run waits for it
    parts: str = ""         # the store's folder of parts, writable: only for a step of kind lab


@dataclasses.dataclass
class Ended:
    """How a step ended. After run_step returns, nothing it started is alive."""
    why: str                # exit | signal | limit (longer than limit_s) | memory (over ram_gb) | disk (full) | stopped | machinery
    exit: int | None        # the exit code; None if it did not end by itself
    signal: int = 0
    wall_s: float = 0.0
    cpu_s: float = 0.0
    peak_mb: int = 0
    left: int = 0           # processes that were still there when the step's own command had ended, and were ended
    undeclared: tuple = ()  # paths it tried to read that it does not declare, where that can be known
    note: str = ""          # one line for a person, for machinery above all


def run_step(step, view, out, limits):
    """Starts a step that is not sealed: graph.Step, View, an empty folder for outputs, Limits -> Ended.

    Not sealed: the step sees its declared files in its own folders and a clean environment, but nothing stops it from
    opening an absolute path. A process of its own (supervise.py) watches it and ends everything it started."""
    caches = f"{limits.tmp}/.cache-links"
    os.makedirs(caches)
    for name, folder in limits.caches.items():
        os.symlink(folder, f"{caches}/{name}")
    env = {**limits.env, "HOME": limits.home, "TMPDIR": limits.tmp, "PIPE_SRC": view.src, "PIPE_DEP": view.dep, "PIPE_IN": view.inputs,
           "PIPE_OUT": out, "PIPE_CACHE": caches, "PIPE_REPORT": limits.report}
    if limits.parts:
        env["PIPE_PARTS"] = limits.parts
    ram_mb = max(16, int(limits.ram_gb * 1024))
    # The watcher ends a step that is over its limit. The kernel's own limit lies a little higher, for what grows faster than
    # it looks: a kill by the kernel shows up in counters of the whole machine, which other people's jobs may read.
    env.setdefault("PIPE_MARK", os.urandom(8).hex())
    most_mb = ram_mb + max(ram_mb // 4, 256)
    weight = weight_of(step)
    prefix, scope = scope_command(most_mb, env["PIPE_MARK"], weight)
    below = scope_kind() == "slice"
    argv = [f"{view.src}/{step.run[0]}", *step.run[1:]]
    task = {"argv": argv, "cwd": view.src, "env": env, "log": limits.log, "limit_s": limits.limit_s, "ram_mb": ram_mb,
            "scope": scope, "disks": [out, limits.tmp], "alive": limits.alive, "rather": slices.step_score()}
    p = subprocess.Popen([*prefix, sys.executable, "-I", "-S", f"{HERE}/supervise.py"], stdin=subprocess.PIPE,
                         stdout=subprocess.PIPE, stderr=subprocess.PIPE, start_new_session=True, env=_scope_env())
    wrong = slices.take(p.pid, scope, most_mb, weight) if below else ""
    if wrong:   # it has not been told what to do yet, so nothing of the step was started
        p.communicate()
        return Ended("machinery", None, note=f"systemd gave the step no scope of its own in {slices.inside()}: {wrong}")
    said, errors, late, began = b"", b"", None, time.monotonic()
    looked, stood = began, 0.0
    try:
        p.stdin.write(json.dumps(task).encode() + b"\n")
        p.stdin.flush()
        streams = {p.stdout: "said", p.stderr: "errors"}
        while streams:
            for f in select.select(list(streams), [], [], 0.1)[0]:
                data = os.read(f.fileno(), 1 << 16)
                if not data:
                    del streams[f]
                elif f is p.stdout:
                    said += data
                else:
                    errors += data
            if limits.stop.is_set() and not p.stdin.closed:
                p.stdin.close()
            now = time.monotonic()
            if now - looked > supervise.STOOD_S:   # the engine itself stood still, and the watcher with it
                stood += now - looked
                late = late and late + now - looked
            looked = now
            if late is None and (now - began - stood > limits.limit_s + 60 or p.stdin.closed):
                late = now + 30
            if late and time.monotonic() > late:
                break  # the watcher itself hangs
    except BrokenPipeError:
        errors += p.stderr.read()
    finally:
        try:
            p.stdin.close()
        except BrokenPipeError:
            pass
        if late and time.monotonic() > late:
            p.kill()
        p.wait()
        p.stdout.close()
        p.stderr.close()
    text = errors.decode(errors="replace").strip().splitlines()
    try:
        ended = Ended(**json.loads(said.split(b"\n")[0]))
        if ended.why == "machinery" and text:
            ended.note += f": {text[-1]}"
        return ended
    except ValueError:
        # nothing of supervise.py is left (somebody killed both its processes, or it never came up): end what it can no longer end
        if scope:
            end_scopes(scope)
        sweep(env["PIPE_MARK"])
        why = "stopped" if limits.stop.is_set() else "machinery"
        return Ended(why, None, wall_s=round(time.monotonic() - began, 3),
                     note=f"the step's watcher ended without an answer (exit {p.returncode})" + (f": {text[-1]}" if text else ""))


FIRST = 1000   # ten times what systemd gives a scope, a service or a container by itself
_scopes = None
_asking = threading.Lock()


def scope_kind():
    """"user" or "system" where systemd can give a step its own scope with a memory limit, else "" (a container, for example). "slice": in a
    slice below the limit of all jobs of this machine, which a user's own systemd cannot use (slices.py)."""
    global _scopes
    with _asking:  # the first steps start side by side, and all of them need the answer
        if _scopes is None:
            said = os.environ.get("PIPE_SCOPES") or "auto"  # "none" switches them off
            if said not in ("auto", "none", "user", "system", "slice"):
                raise PipeError(f"PIPE_SCOPES is {said!r}, must be auto, none, user, system or slice")
            if said in ("auto", "slice") and slices.inside() and slices.sudo():
                said = "slice"
            elif said == "slice":
                raise PipeError(f"PIPE_SCOPES is slice, but pipe is not in a slice below {slices.parent()}, or sudo asks for a password")
            if said == "auto":
                said = "none"
                if shutil.which("systemd-run") and os.path.exists("/sys/fs/cgroup/cgroup.controllers"):
                    kind = "system" if os.geteuid() == 0 else "user"
                    if _systemd([*_scope_words(kind), "-p", "MemoryMax=64M", "true"]):
                        said = kind
            _scopes = "" if said == "none" else said
        return _scopes


def _systemd(argv):
    try:
        return subprocess.run(argv, env=_scope_env(), stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                              timeout=30).returncode == 0
    except (OSError, subprocess.TimeoutExpired):  # OSError: there is no such program here
        return False


def end_scopes(name):
    """Ends everything in the scopes of this name; it may hold a *."""
    if scope_kind():
        _systemd([*{"user": ["systemctl", "--user"], "slice": ["sudo", "-n", "systemctl"]}.get(scope_kind(), ["systemctl"]), "kill", "--signal=KILL", name])


def _scope_env():
    env = dict(os.environ)
    env.setdefault("XDG_RUNTIME_DIR", f"/run/user/{os.getuid()}")
    return env


def weight_of(step):
    """The CPUWeight of a step's scope, 0 = as the engine's own. PIPE_FIRST names the entries whose steps go before whatever else this machine
    does: they get the time they ask for, and the rest is shared by the others."""
    return FIRST if step.entry in os.environ.get("PIPE_FIRST", "").split() else 0


def _scope_words(kind, weight=0):
    words = ["systemd-run", "--scope", "--quiet", "--collect", *(["--user"] if kind == "user" else [])]
    with open("/proc/self/cgroup", encoding="utf-8") as f:
        path = next((line[3:].strip() for line in f if line.startswith("0::")), "")
    parts = path.split("/")
    if kind == "user":  # only what this user's own systemd manages has slices it can use
        parts = parts[next((i + 1 for i, x in enumerate(parts) if x.startswith("user@")), len(parts)):]
    slices = [x for x in parts if x.endswith(".slice")]
    if slices:  # stay under the limits the engine itself was started with
        words.append(f"--slice={slices[-1]}")
    if weight:
        words += ["-p", f"CPUWeight={weight}"]
    elif slices:
        try:
            with open(f"/sys/fs/cgroup{path}/cpu.weight", encoding="ascii") as f:
                words += ["-p", f"CPUWeight={int(f.read())}"]
        except (OSError, ValueError):
            pass
    return words


def scope_name(mark):
    return f"{os.environ.get('PIPE_SCOPE_NAME', 'pipe-step-')}{mark}"


def scope_command(ram_mb, mark, weight=0):
    """(what comes before the command, the scope's name). In a slice nothing comes before it: slices.take() puts the process into the scope."""
    kind = scope_kind()
    if not kind:
        return [], ""
    name = f"{scope_name(mark)}-{os.urandom(3).hex()}.scope"
    if kind == "slice":
        return [], name
    return [*_scope_words(kind, weight), f"--unit={name}", "-p", f"MemoryMax={ram_mb}M", "-p", "MemorySwapMax=0", "--"], name


def sweep(mark):
    """Ends every process whose PIPE_MARK begins so, and returns how many it could not end. For the case that engine and watcher were
    killed at once. Only what a step of this very run started has such a mark; what cleared its environment is only found by its scope."""
    found, needle = [], f"PIPE_MARK={mark}".encode()
    for _ in range(200):
        found = []
        for pid, (_, started) in supervise.processes().items():
            try:
                with open(f"/proc/{pid}/environ", "rb") as f:
                    if any(x.startswith(needle) for x in f.read().split(b"\0")):
                        found.append((pid, started))
            except OSError:
                continue
        if not found:
            break
        for pid, started in found:
            supervise.end(pid, started)
        time.sleep(0.02)
    return len(found)


# ---------------------------------------------------------------- what an end means

def judge(ended, report, limits, bad_report="", bad_outputs=""):
    """(verdict, message) of one try."""
    said = report.get("verdict")
    message = report.get("message", "")
    if ended.why == "stopped":
        return "STOPPED", "stopped"
    if ended.why == "machinery":
        return "INFRA", ended.note
    if ended.why == "memory":
        return "INFRA", f"used more than its ram_gb = {limits.ram_gb:g}"
    if ended.why == "disk":
        return "INFRA", "the disk ran full while it ran"
    if ended.undeclared:
        return "BROKEN", "it reads what its src does not name: " + ", ".join(ended.undeclared[:5])
    if ended.why == "limit":
        return "FAIL", f"ran longer than its limit_s = {limits.limit_s:g} and was ended"
    if ended.why == "signal":
        return "FAIL", f"crashed: signal {ended.signal} ({signal.strsignal(ended.signal)})"
    if bad_report or bad_outputs:
        return "BROKEN", bad_report or bad_outputs
    if ended.exit == 0:
        tests = report.get("tests")
        if said in (None, "PASS") and tests and not tests["run"]:
            why = ", ".join(f"{n} {k}" for k, n in (tests.get("why") or {}).items()) if isinstance(tests.get("why"), dict) else ""
            text = f"{NO_TEST} ({message or str(tests.get('skipped', 0)) + ' skipped' + (': ' + why if why else '')})"
            return ("PASS", text) if said else ("UNSURE", f"{text}, so it proves nothing")  # with a PASS the step says itself that this is in order
        return (said if said else "PASS"), message
    if said in ("UNSURE", "INFRA", "BROKEN"):
        return said, message or f"exit {ended.exit}"
    crashed = ended.exit - 128 if 128 < (ended.exit or 0) < 160 else 0  # how a shell passes on that a program of it crashed
    return "FAIL", message or f"exit {ended.exit}" + (f", a program in it ended by signal {crashed} ({signal.strsignal(crashed) or 'unknown'})" if crashed else "")


def decide(kind, tries):
    """What follows from the tries so far, each {verdict, view, message, seen?}. Returns ("end", verdict, message) or
    ("again", view, message). One retry rule, README.md: INFRA again at most twice; a red step once more, alone and with the
    whole repository in view, so that a red test, a flaky one and a forgotten input can be told apart; a lab that gave no answer
    once more, beside the others."""
    last = tries[-1]
    v, message = last["verdict"], last["message"]
    if v in ("BROKEN", "STOPPED"):
        return "end", v, message
    if v == "UNSURE":
        if kind == "lab" and all(t["verdict"] == "INFRA" for t in tries[:-1]):   # a server that was slow, or that ended badly after all had held
            return "again", last["view"], message
        return "end", *settle(tries, v, message)
    if v == "INFRA":
        # A machine OOM is machinery. Only a second breach of the step's own (now increased) limit is a failure.
        if last.get("why") == "memory" and any(t.get("why") == "memory" for t in tries[:-1]):
            return "end", "FAIL", f"{message} after an earlier memory limit"
        if sum(t["verdict"] == "INFRA" for t in tries) < INFRA_TRIES and kind != "effect":
            return "again", last["view"], message
        return "end", *settle(tries, v, message)
    answers = [t for t in tries if t["verdict"] in ("PASS", "FAIL")]
    red = [t for t in answers if t["verdict"] == "FAIL"]
    if v == "PASS":
        if not red:
            unsure = next((t for t in tries if t["verdict"] == "UNSURE"), None)
            return "end", "PASS", f"{NO_ANSWER_BEFORE}: {unsure['message']}" if unsure else message
        if last["view"] == "whole":
            return "again", "declared", "green with the whole repository in view: once more with its declared files"
        return "end", "UNSURE", f"red, then green with the same inputs. First: {named(red[0])}"
    if kind in ("effect", "fetch"):
        return "end", "FAIL", message
    if len(answers) == 1:
        return "again", "whole", message
    if any(t["verdict"] == "PASS" for t in answers):
        text = "an input is missing in src: green with the whole repository in view, red with its declared files"
        seen = next((t.get("seen") for t in answers if t["verdict"] == "PASS"), None)
        if seen:
            text += f". It reads: {', '.join(seen[:6])}" + (f" and {len(seen) - 6} more" if seen[6:] else "")
        elif seen is None:
            text += ". Its name is not known here: this disk does not note reads"
        else:
            text = "red with its declared files, green with the whole repository in view, red again. It read no file that src does not name: " \
                   "either it only looks whether one is there, or it changes its answer by itself"
        return "end", "BROKEN", text
    return "end", "FAIL", message


def named(tried):
    """The message of a try, after the name of the test that it is from, if its report names one."""
    test = next((f["test"] for f in tried.get("report", {}).get("findings", []) if f.get("test") and f["message"] == tried["message"]), None)
    return f"{test}: {tried['message']}" if test else tried["message"]


def settle(tries, verdict, message):
    """(verdict, message) of a step that gets no further try: one that was red never ends as anything milder."""
    red = next((named(t) for t in tries if t["verdict"] == "FAIL"), None)
    if red is None or verdict == "FAIL":
        return verdict, message
    if any(t["verdict"] == "PASS" for t in tries):
        return "UNSURE", f"red, then green, and no further answer ({message}). First: {red}"
    return "FAIL", f"{red} (its second try gave no answer: {message})"


# ---------------------------------------------------------------- the engine

def fits(free, growth, limit, held):
    """After this reservation any single step, including this one, must be able to reach its limit.
    free is the budget less existing reservations. growth is the largest existing limit minus its reservation."""
    return held + max(growth, limit - held) <= free


def share(step, ram_gb, seen, most, free):
    """(cores available to the step, cores held for it, GB held for it), or None if too few cores are free.
    seen is (peak MB, busy cores) from plan.sizes, absent for unknown steps and retries. Always check fits() as well."""
    want = min(step.cores, most)
    if seen is None or step.cls == "timing" or step.kind in ("lab", "effect"):
        cores = min(want, int(free))
        return (cores, cores, ram_gb) if cores >= (want + 1) // 2 else None
    peak_mb, busy = seen
    cores = min(want, max(LEAST_CORES, math.ceil(busy * 2 - 1e-6) / 2))   # up to the next half
    held = min(ram_gb, max(LEAST_GB, 1.5 * peak_mb / 1024))
    return (want, cores, held) if cores <= free else None


def flaw(r):
    """Why this record of a check is no clean pass, or "": only the first try counts, with nothing left out."""
    if r["verdict"] != "PASS":
        return f"it was {r['verdict']}"
    if r["tries"]:
        return "it passed only when it ran again"
    said = next((f["message"] for f in r["findings"] if f["message"].startswith((RED_BEFORE, NO_ANSWER_BEFORE, LEFT_OUT))), "")
    return said


def doubt(step, r):
    """Why the green record of a takeable check (keys.takeable) is not believed here and today, or ""."""
    if flaw(r):
        return flaw(r)
    if r["image"] == "unsealed" or r["image"] != keys.checker(step.needs, os.environ.get("PATH", "")):
        return "it was checked with other programs"
    try:   # of the run that really was one: a taken answer is never the start of the next one's days
        began = datetime.datetime.fromisoformat((r["reused_from"] or r)["began"]).timestamp()
    except (KeyError, TypeError, ValueError):
        return "nobody knows when it was run"
    return "it was really run more than 14 days ago" if time.time() - began > AGE_S else ""


def fewer(before, now):
    """What a check's counts of tests say against those of its last real run with the same inputs and programs, or "". Outside the build image
    nothing stops a test from reading a file that no step names, so fewer tests from the same inputs is something for a person."""
    if not before or before["verdict"] != "PASS" or before["image"] != now["image"] or not before["tests"] or not now["tests"]:
        return ""
    (ran, skipped), (ran_now, skipped_now) = ((t["run"], t.get("skipped", 0)) for t in (before["tests"], now["tests"]))
    if ran_now >= ran and skipped_now <= skipped:
        return ""
    return (f"fewer tests than the same inputs gave before: {ran_now} run and {skipped_now} skipped now, {ran} and {skipped} on "
            f"{before['machine']}, {before['began']}")


def no_private(names):
    return f"{', '.join(names)} is not set: this step runs only where the private file is, on the machine that publishes"


class Task:
    """One step on its way through a run."""

    def __init__(self, step):
        self.step = step
        self.state = "waiting"   # waiting | running | again | done | skipped
        self.key = self.material = None
        self.tries = []
        self.next = ("declared", 1.0)   # view and memory factor of the next try
        self.result = None
        self.lock = None
        self.way = 0.0           # seconds from its start to the end of everything that waits for it
        self.ready = False       # what it needs is there: it only waits for room
        self.since = 0.0         # when its try began
        self.held = 0.0          # since when there is no room for it
        self.grant = (0, 0.0)    # cores and GB while it runs
        self.looked = 0.0
        # only with a door (far.py)
        self.away = None         # where it is while it runs, if not here
        self.sought = False      # the shared store was asked for it
        self.waits = None        # since when it waits for the machine that runs effects
        self.promised = False    # another machine will take it, only not yet
        self.unasked = False     # a cold run leaves it out on purpose
        self.lost = 0            # how often it went away and nothing came back
        self.note = ""           # why it cannot run elsewhere
        self.given = None        # {dep: result} as the run sent them with this one step (work.py). Another step may have got other files of the same dep


class Engine:
    def __init__(self, run, tree, folders, store, machine, *, cores, ram_gb, fresh=False, anew=(), keep_going=False, say=print, estimate=None,
                 far=None, given=None, grows=None, early_cores=None, before=None, after=None, excuse=None, preflight=None):
        self.run, self.tree, self.folders, self.store, self.machine = run, tree, folders, store, machine
        self.cores, self.ram_gb = cores, ram_gb
        self.fresh, self.anew, self.keep_going, self.say = fresh, set(anew), keep_going, say
        self.far = far           # other machines and their store (far.Far), or None
        self.packs = None        # what other machines have in their object caches (packs.Packs), or None
        self.saved = None        # the build image as another machine saved it (saved.Saved), or None
        self.given = given       # {step: result} that stand for effects, which are not run (--cold), or None
        self.lists = {}          # {step: file}: what it took in when the release was made (cold.lists, --same-bytes)
        self.grows = grows       # a build still makes the input folders (stages.Growing), or None
        self.preflight = preflight  # order only: the gate and its fetch run first, without changing the keys of shared builds
        self.all_cores = cores
        self.cores = early_cores or cores if grows else cores   # so many while it is at it
        self.asked = 0.0         # when it was last looked at
        self.estimate = estimate or (lambda name: None)
        self.sizes = lambda name: None          # name -> (peak MB, cores busy) of its last passes (share); who starts the engine sets it
        self.again_checks = False      # --again-checks: every check runs; who starts the engine sets these three
        self.doubted = frozenset()     # steps whose green is never taken: those in quarantine
        self.sample = SAMPLE
        self.asks = before or (lambda step: "")            # asked right before a step starts: a text stops the run with it
        self.after = after or (lambda step, verdict: None)  # told how every step of this engine ended
        self.excuse = excuse or (lambda result, findings: None)  # FAIL or UNSURE -> {"reason", "by"} if somebody accepted it before
        self.stop = threading.Event()   # somebody stopped the run
        self.stopped_by = ""
        self.cut = threading.Event()    # ends the steps that run: stop, or a red gate
        self.ended = queue.Queue()
        self.tasks = {}
        self.before = {}         # step -> the line with which it ended before an earlier engine of this run went away
        self.halt = None         # (verdict, text): why no new step is started
        self.alone = None        # the step that runs with nothing beside it
        self.files = {}          # step -> its files of the repository, a submodule as all of its files
        self.laid = set()        # paths of the repository that lie in the run's source folder
        self.looks = {}          # file of the run's source folder -> how it looks as long as nobody writes into it
        self.whole = None        # the same for the folder with the whole repository, once a red step needed it
        self.alike = collections.Counter()   # files of the repository -> how many checks see just these
        self.views = {}          # the same files -> (the folder that those checks share, {what lies in it: how it looks})
        self.laying, self.sealing = threading.Lock(), threading.Lock()
        self.copies = {}         # copy of an input folder's file -> [lock, how it looks]
        self.began = time.monotonic()

    def halt_now(self, by=""):
        """From a signal or the door: ends what runs. The same command later goes on with this run. by: who wants it, for the journal's last line."""
        self.stopped_by = self.stopped_by or by
        self.stop.set()
        self.cut.set()

    def image(self, step):
        return keys.image_of(step, self.machine.name)

    def cache_image(self, step):
        """What a cache's content was made with: the build image, or this machine as it is now."""
        image = self.image(step)
        return keys.this_machine(self.machine.name) if image.startswith("unsealed") else image

    def seen(self, t):
        """What its last passes took, for share(). A step that runs again gets all that it names: what was seen of it did not hold."""
        return None if t.tries else self.sizes(t.step.name)

    def answered(self, step):
        """May an earlier green of this check answer for it in this run?"""
        return keys.takeable(step) and not (self.fresh or self.again_checks or step.name in self.anew or
                                            {step.name, step.name.partition("@")[0]} & self.doubted)

    def reuses(self, t):
        """May its result come from a store?"""
        return (t.step.reused and not self.fresh and t.step.name not in self.anew) or self.answered(t.step)

    # ------------------------------------------------------------ the loop

    def go(self, steps, afterwards=None):
        """Runs these steps (dependencies first). Returns the run's verdict. afterwards() may name steps that are wrong all the same."""
        if not steps and not self.grows:
            raise PipeError("there is no step to run, and nothing is not green")
        self.tasks = {s.name: Task(s) for s in steps}
        self._ways()
        self._take_over()
        if os.environ.get("PIPE_SEAL") == "none":
            self.say("PIPE_SEAL=none: build and pack steps run outside the build image. What they make counts only on this machine, and no effect gives it out")
        for d in ("work", "src", "views", "whole", "in"):
            make_away(f"{self.run.path}/{d}")
        self.lay_sources(steps)
        for name, r in (self.given or {}).items():
            if name in self.tasks:
                self.tasks[name].state, self.tasks[name].result, self.tasks[name].key = "done", r, r["key"]
                self.run.keep(r)
                self.run.journal.write("end", step=name, key=r["key"], verdict=r["verdict"], wall_s=0.0, message="as it was in the release")
        if self.far:
            self.far.join(self)
        self._resume()
        while True:
            self._grown()
            self.pressure = False
            self._start_ready()
            if not any(t.state == "running" for t in self.tasks.values()):
                if self._grown():
                    continue   # the store had the last of what a stage waited for, so no step's end led to this look
                if self.stop.is_set() or not (self._waits_for_others() or (self.grows and self.grows.beside and not self.halt)):
                    break
            try:
                self._take_in(*self.ended.get(timeout=0.5))
            except queue.Empty:
                self._accepted()
        return self._close(afterwards)

    def _ways(self):
        for t in self.tasks.values():
            t.way = 0.0
        for t in reversed(list(self.tasks.values())):
            t.way += self.estimate(t.step.name) or t.step.est_s
            for d in t.step.deps:
                self.tasks[d].way = max(self.tasks[d].way, t.way)

    def _grown(self):
        """Takes in what the build beside the engine has finished since the last look: its files, and the steps that can start with them.
        True if there was something."""
        if not self.grows or not self.grows.open or self.halt or self.stop.is_set() or (self.grows.beside and time.monotonic() - self.asked < 1):
            return False
        self.asked = time.monotonic()
        try:
            found = self.grows.look()
            if not found:
                return False
            stages, steps = found
            for s in steps:
                t = self.tasks.get(s.name)
                if t and dataclasses.replace(s, why=t.step.why) != t.step:   # it ran without some of its files, or has none for its words
                    raise PipeError(f"[{s.entry}] could start before all of its files were there ({self.grows.later(t.step, s)} came later): its deps "
                                    "must name the stage that makes them, as \"stage:NAME\"")
            new = [s for s in steps if s.name not in self.tasks]
            self.lay_sources(new)
        except PipeError as e:
            self._halt(e.verdict, str(e))
            return False
        self.tasks.update({s.name: Task(s) for s in new})
        self._ways()
        if not self.grows.open:
            self.cores = self.all_cores
        self.say(f"the build has finished {', '.join(stages)}: {len(new)} more steps can start" +
                 (f"; still in the making: {', '.join(self.grows.open)}" if self.grows.open else ", and that was all of it"))
        return True

    def lay_sources(self, steps):
        """The run's source folder: every file that one of these steps names."""
        # a submodule that is not here stops the step that has to run (_lay_view), not one that the store has
        gone = {p for p in {p for s in steps for p in s.src} if self.tree.files[p][0] == keys.SUBMODULE and self.tree.away(p)}
        self.files.update({s.name: self.tree.expand(p for p in s.src if p not in gone) for s in steps})
        self.alike.update(tuple(self.files[s.name]) for s in steps if s.kind == "check")
        src, new = f"{self.run.path}/src", {p for s in steps for p in s.src} - gone - self.laid
        with self.laying:   # a red step beside this may just have the whole repository laid out, with the same index
            self.looks.update({p: _look(f"{src}/{p}") for p in self.tree.export(src, sorted(new))})
        self.laid |= new

    def _take_over(self):
        """If this run's last engine was killed, its steps are being ended just now. Waits for that, and ends what is left where the
        watchers were killed too."""
        import seal as seals
        sealed = any(seals.sealed(t.step) for t in self.tasks.values())
        end_scopes(f"{scope_name(self.run.mark)}-*")
        left = sweep(self.run.mark) or (sealed and seals.end_left(self.run.mark))
        # once more after the wait: its last container may just have been in the making
        if left or not self.run.steps_ended(wait_s=60) or (sealed and seals.end_left(self.run.mark)):
            raise infra(f"steps of the engine that ran {self.run.name} before are still alive and cannot be ended: look for processes with "
                        f"PIPE_MARK={self.run.mark}-… in their environment, and with `docker ps -a --filter label=kiln.run={self.run.mark}` for "
                        f"containers, end them, then start the same command again")

    def _resume(self):
        """What ended in this run before the engine was killed or stopped stays ended."""
        self.before = {e["step"]: e for e in formats.Journal.read(self.run.journal_path) if e["ev"] == "end" and e["verdict"] not in ("INFRA", "STOPPED")}
        for t in self.tasks.values():
            try:
                if t.state != "done" and t.step.name in self.before and self._make_key(t):
                    self._had_ended(t)
            except PipeError:
                pass  # it is said when the step's turn comes
        done = sum(t.state == "done" for t in self.tasks.values())
        if done:
            self.say(f"goes on with run {self.run.name}: {done} of {len(self.tasks)} steps had ended")

    def _had_ended(self, t):
        """Did this run end the step before, with the key it has now? On another machine than that one its key is known only later, once
        what it needs has come from the shared store."""
        e = self.before.pop(t.step.name, None)
        r = self.run.result(t.step.name) if e and e["key"] == t.key else None
        if r and r["reused_from"] and t.step.kind == "check" and not self.answered(t.step):
            return False
        if not r or r["key"] != t.key or r["verdict"] != e["verdict"] or not all(self.store.get(o["sha256"]) for o in r["outputs"]):
            return self._had_passed_earlier(t)
        t.state, t.result = "done", r
        self._gate(t)
        if self.far:
            self.far.passed(t)
        return True

    def _had_passed_earlier(self, t):
        """Beside a build that goes on after an answer: a check of the run before, on the same files."""
        if t.step.kind == "check" and self.again_checks:
            return False
        r = self.run.earlier and t.step.kind in ("check", "lab") and self.run.earlier.result(t.step.name)
        if not r or r["reused_from"] or r["key"] != t.key or r["verdict"] != "PASS" or not all(self.store.get(o["sha256"]) for o in r["outputs"]):
            return False
        self.run.keep(r)
        self.run.journal.write("end", step=t.step.name, key=t.key, verdict="PASS", wall_s=0.0, message=f"as it was in {self.run.earlier.name}")
        t.state, t.result = "done", r
        return True

    def _passed(self, t):
        return t.state == "done" and (t.result["verdict"] == "PASS" or self.run.accepted(t.step.name, t.key))

    def _make_key(self, t):
        """The key needs the dependencies' outputs; False while one of them is missing."""
        if t.key is None:
            deps = [self.tasks[d] for d in t.step.deps]
            if not all(self._passed(d) for d in deps):
                return False
            digests = keys.digests_for(t.step, {d.step.name: d.result for d in deps})
            t.material = keys.material(t.step, self.tree, self.folders, digests, image=self.image(t.step))
            t.key = self.store.put_bytes(t.material)
            t.tries = self.run.red_tries(t.step.name, t.key)
            if t.tries:  # it was red before the engine was stopped or killed: that still counts
                _, view, _ = decide(t.step.kind, t.tries)
                t.state, t.next = "again", (view, 1.0)
        return True

    def _start_ready(self):
        """Longest remaining way first. What does not fit now lets smaller ones pass, but not for ever."""
        while not self.stop.is_set() and not self.halt:
            changed = any([self._look_at(t) for t in self.tasks.values() if t.state == "waiting" and not t.ready])
            if self.halt or (self.alone and not self.far):
                return
            again = [t for t in self.tasks.values() if t.state == "again"]
            waiting = sorted((t for t in self.tasks.values() if t.state == "waiting" and t.ready), key=lambda t: -t.way)
            beside = [t for t in again if t.step.gate or self._blocks(t)]
            alone = [t for t in again if t not in beside] + [t for t in waiting if t.step.cls == "timing"]
            running = [t for t in self.tasks.values() if t.state == "running" and t.away is None]
            full = False
            for t in beside + [t for t in waiting if t.step.cls != "timing"]:
                if self.halt:
                    return
                # a lab goes to a helper first: here is where the compilers are, and the lab mods and the labs stay beside each other there
                if self.alone:   # nothing starts here beside that one, the helpers go on
                    changed |= self.far.give(t)
                elif (full or t.step.kind == "lab") and self.far and self.far.give(t) or not full and self._start(t, running):
                    changed = True
                elif t.held and time.monotonic() - t.held > PATIENCE_S:
                    full = True  # nothing smaller goes past it any more, only to other machines
            if not changed and self.far and any([self.far.give(t) for t in alone if t.step.cls == "timing"]):
                continue   # each has a helper for itself that had nothing to do
            if not changed:
                if self.alone:
                    return
                # alone: also without the build beside the engine, which may be why the step was red or its machine had no room
                if alone and not running and not self.halt and not (self.grows and self.grows.beside):
                    if self._start(alone[0], running, alone=True) and not self.alone:
                        continue   # no room for it here, or the store had it: with nothing running the run would end before the next one
                return

    def _blocks(self, t):
        """A red build step that ended quickly and that others wait for. Its next try runs beside the others: alone it would come at the end of
        the run, and only then somebody would know that all of that is still missing. Not beside a build outside this run, which may be the cause."""
        return t.step.kind == "build" and t.tries[-1]["wall_s"] <= QUICK_S and not (self.grows and self.grows.beside) and \
            any(t.step.name in x.step.deps and x.state == "waiting" for x in self.tasks.values())

    def _look_at(self, t):
        """A step that waits: must it be left out, does it need no run? True if that ended it; else it may be ready."""
        s = t.step
        deps = s.deps
        if self.preflight and s.name != self.preflight and s.kind != "fetch":
            gate = self.tasks[self.preflight]
            if gate.state not in ("done", "skipped"):
                return False
            deps = [*deps, self.preflight]
        bad = [d for d in deps if self.tasks[d].state == "skipped" or (self.tasks[d].state == "done" and not self._passed(self.tasks[d]))]
        if bad:
            if any(self.tasks[d].state == "done" and self.tasks[d].result["verdict"] == "UNSURE" for d in bad):
                return False  # a person may still accept it
            t.state, t.unasked = "skipped", all(self.tasks[d].unasked for d in bad)
            self.run.journal.write("skip", step=s.name, because=bad)
            return True
        if self.given is not None and s.kind == "effect":
            t.state, t.unasked = "skipped", True
            self.run.journal.write("skip", step=s.name, because=["a cold run has no effects"])
            return True
        try:
            if not self._make_key(t):
                return False
        except PipeError as e:  # a dependency did not make what this step takes of it
            self._finish(t, e.verdict, str(e))
            return True
        if self._had_ended(t):
            return True
        lacks = [n for n in s.needs if not self.machine.offers(n)]
        unset = [n for n in s.private if not os.environ.get(n)]
        if s.problem:
            self._finish(t, "BROKEN", s.problem)
        elif s.shard == "sum":
            self._add_up(t)
        elif t.state != "again" and self.reuses(t) and (self._take(t) or (self.far and self.far.seek(t))):
            pass
        elif open_ := self._unsealed(t):
            self._finish(t, "INFRA", f"it would give out what was built outside the build image ({', '.join(open_[:3])}): run it without PIPE_SEAL=none")
        elif lacks:
            return self._elsewhere(t, f"this machine does not offer {', '.join(lacks)}: start it on one that does, or add --has", lacks)
        elif unset:
            self._finish(t, *settle(t.tries, "INFRA", no_private(unset)))
        elif t.state != "again":
            t.ready = True
        return not t.ready

    def _elsewhere(self, t, text, lacks=()):
        """A step that this machine cannot run. True if something about it changed, False if it waits for a machine that can."""
        other = self.far.elsewhere(t, lacks) if self.far else None
        t.promised = other is False
        if other is None:
            self._finish(t, *settle(t.tries, "INFRA", text + t.note), t.tries[-1] if t.tries else None)
        return other is not False

    def mine(self, t):
        """Takes the lock on a result that others may make too. False while another engine of this machine makes it: look again
        soon. When it was made in the meantime, it is taken, and the step is done."""
        if not (t.step.reused and self.reuses(t)) or t.lock is not None:   # two engines may run one check side by side: each asked
            return True
        if t.looked and time.monotonic() - t.looked < 0.4:
            return False
        t.looked = time.monotonic()
        t.lock = self.store.try_lock(t.step.name, t.key)
        if t.lock is None:
            t.held = 0.0
            return False
        if not t.tries:
            self._take(t)
        return True

    def held(self, t):
        """The last question before a step starts, here or on another machine. True if somebody stops the run with it."""
        no = self.asks(t.step)
        if no:
            self._unlock(t)
            self._halt("STOPPED", no)
        return bool(no)

    def _unsealed(self, t):
        """For an effect: the steps behind it whose outputs were built outside the build image. Nobody can say what is in those."""
        if t.step.kind != "effect" or os.environ.get("PIPE_SEAL") == "test":
            return []
        import seal as seals
        behind, look = set(), list(t.step.deps)
        while look:
            name = look.pop()
            if name not in behind:
                behind.add(name)
                look += self.tasks[name].step.deps
        return sorted(n for n in behind if self.tasks[n].step.kind in seals.SEALED and self.tasks[n].result["seal"] == "none")

    def _start(self, t, running, alone=False):
        """Starts a step if there is room for it beside the running ones, here or on another machine. True if something about it changed."""
        s = t.step
        view, more = t.next
        ram = s.ram_gb * more
        lacks = [n for n in s.needs if not self.machine.offers(n)]
        if lacks:  # it ran elsewhere before
            return self._elsewhere(t, f"this machine does not offer {', '.join(lacks)}", lacks)
        if ram > self.ram_gb and not running:
            return self._elsewhere(t, f"needs {ram:g} GB of memory, this machine has {self.ram_gb:g} for the engine: start it on a bigger one")
        if view == "whole" and any(x.next[0] == "whole" for x in running):
            return False  # what a step reads there is told by the files' read times: one at a time
        got = share(s, ram, self.seen(t), self.cores, int(self.cores * OVERSELL) - sum(x.grant[0] for x in running))
        cores, held_cores, held_gb = got or (0, 0, 0.0)
        free = self.ram_gb - sum(x.grant[1] for x in running)
        growth = max((x.step.ram_gb * x.next[1] - x.grant[1] for x in running), default=0)
        young = sum(x.grant[1] for x in running if time.monotonic() - x.since < GROWS_S)
        room = got and fits(free, growth, ram, held_gb)
        if room:
            available, pressed = self.machine.memory()
            self.pressure |= pressed   # even before the first step: wait for memory instead of closing an unfinished run
            room = not pressed and (not running or held_gb + young <= available)
        if not room:
            if self.far and self.far.give(t):
                return True
            t.held = t.held or time.monotonic()
            return False
        low = self.run.disk_low()
        if low and not running:
            self.tidy_store()
            low = self.run.disk_low()
            if low:
                self._halt("INFRA", low)
                return True
        if low:
            return False
        if not self.mine(t):
            return False
        if t.state == "done" or self.held(t):
            return True
        t.state, t.away, t.grant, t.since, t.held = "running", None, (held_cores, held_gb), time.monotonic(), 0.0
        running.append(t)
        self.alone = t if alone else None
        self.started(t, view, cores, ram, t.grant)
        threading.Thread(target=self._work, args=(t, view, cores, ram), daemon=True, name=s.name).start()
        return True

    def _add_up(self, t):
        faults, tests = shards.add_up([self.tasks[d].result for d in t.step.deps])
        if faults:
            verdict, message = "BROKEN", faults[0]
        elif not tests["run"]:
            verdict, message = "UNSURE", f"{NO_TEST} in any shard ({tests['skipped']} skipped), so it proves nothing"
        else:
            verdict, message = "PASS", ""
        tried = {**self._no_try(t, "declared", 0.0, message, verdict), "report": {"tests": tests, "findings": [{"message": f} for f in faults[:50]]}}
        self._finish(t, verdict, message, tried)

    def started(self, t, view, cores, ram, held):
        """cores: what it may use; ram: its limit; held: (cores, GB) that are held back for it."""
        self.run.journal.write("start", step=t.step.name, key=t.key, **{"try": len(t.tries) + 1}, cores=cores, ram_gb=round(ram, 3), view=view,
                               held=[held[0], round(held[1], 3)])

    def _waits_for_others(self):
        return not self.halt and (self.pressure or any(t.promised or (t.looked and t.lock is None)
                                                       for t in self.tasks.values() if t.state in ("waiting", "again")))

    def _take(self, t):
        r = self.store.result(t.step.name, t.key)
        if not r or unfit(t.step, r["outputs"]) or not self.store.usable(r):
            return False
        if t.step.kind == "check":
            drawn = int(hashlib.sha256(f"{self.run.name}/{t.step.name}".encode()).hexdigest()[:8], 16) % 100 < self.sample
            if drawn or doubt(t.step, r):
                return False
        origin = r["reused_from"] or {"commit": r["commit"], "began": r["began"], "machine": r["machine"]}
        r = {**r, "reused_from": origin, "commit": self.tree.commit, "tree": self.tree.tree, "dirty": self.tree.dirty, "tries": []}
        self.run.keep(r)
        t.state, t.result = "done", r
        self._unlock(t)
        self.run.journal.write("take", step=t.step.name, key=t.key, **{"from": origin})
        self.run.journal.write("end", step=t.step.name, key=t.key, verdict="PASS", wall_s=0.0, message=TAKEN)
        self.say(f"PASS    {t.step.name}  from the store ({origin['machine']}, {origin['began']}" +
                 (f", commit {origin['commit'][:7]})" if t.step.kind == "check" else ")"))
        if self.far:
            self.far.passed(t)
        return True

    def _unlock(self, t):
        if t.lock is not None:
            os.close(t.lock)
            t.lock = None

    # ------------------------------------------------------------ one try, in its own thread

    _seal = _slice = None

    def _docker_slice(self):
        """Where the containers belong that a step starts itself (shims/docker): the path of the slice this run is in, or "" where Docker can put none into it."""
        import seal as seals
        with self.sealing:
            if self._slice is None:
                try:
                    self._slice = (seals.images().cgroup_parent(build=True) or [""])[-1]
                except seals.images().ImageError as e:
                    raise infra(str(e)) from None
        return self._slice

    def _runner(self, step):
        """What starts this step: the seal, or run_step for one that is not sealed."""
        import seal as seals
        if not seals.sealed(step):
            if "docker" in step.needs and "pipeline/image/**" in step.src:   # a check of the image itself: without it no test of it runs
                with self.sealing:
                    self._bring_image()
            return run_step
        with self.sealing:
            if self._seal is None:
                self._bring_image()
                self._seal = seals.Seal(self.tree.files)
        return self._seal.run_step

    def _bring_image(self):
        if self.saved:
            self.saved.bring()
            self.saved = None   # once is enough

    def _cache(self, step, name):
        """The folder of an object cache. What was compiled in the image and outside it never meet, nor what two machines compiled outside it."""
        import seal as seals
        sealed = seals.sealed(step)
        if self.fresh:  # nothing from the store, so nothing out of its caches either: one of them may be what is wrong
            path = f"{self.run.path}/cache/{'image' if sealed else 'here'}/{name}"
            os.makedirs(path, exist_ok=True)
            return path
        return self.store.cache(name, self.cache_image(step))

    def _work(self, t, view, cores, ram):
        self.ended.put((t, self.tried(t, view, cores, ram)))

    def tried(self, t, view, cores, ram):
        """One try, whatever happens in it."""
        try:
            return self._try(t, view, cores, ram)
        except OSError as e:
            if e.errno in (errno.ENOSPC, errno.EDQUOT):
                return self._no_try(t, view, ram, str(stores.disk_full(e, self.run.path)))
            return self._no_try(t, view, ram, f"{type(e).__name__}: {e}")
        except PipeError as e:
            return self._no_try(t, view, ram, str(e), e.verdict)
        except BaseException:  # a fault of the engine must never look like a red test, or hang the run
            return self._no_try(t, view, ram, "pipe itself failed: " + traceback.format_exc(limit=-3).strip())

    @staticmethod
    def _no_try(t, view, ram, message, verdict="INFRA"):
        return {"verdict": verdict, "exit": None, "began": formats.now(), "wall_s": 0.0, "cpu_s": 0.0, "peak_mb": 0, "ram_gb": ram,
                "view": view, "message": message, "log": None, "outputs": [], "report": {}, "why": "machinery"}

    def _try(self, t, view, cores, ram):
        s, n = t.step, len(t.tries) + 1
        work = f"{self.run.path}/work/{s.name}.{n}"  # no ~ in it: a shell quotes that, and tests compare paths that a script printed
        make_away(work)
        for d in ("view/dep", "view/in", "out", "tmp", "home"):
            os.makedirs(f"{work}/{d}")
        try:
            v, must = self._lay_view(t, view, f"{work}/view")
            limits = Limits(cores=cores, ram_gb=ram, limit_s=s.limit_s, env=self._env(s, cores, ram), log=self.run.new_log(s.name),
                            caches={c: self._cache(s, c) for c in s.cache}, tmp=f"{work}/tmp",
                            home=f"{work}/home", report=f"{work}/report.json", stop=self.cut, net=s.net, alive=self.run.alive_path,
                            parts=f"{self.store.root}/part" if s.kind == "lab" else "")
            for c, folder in limits.caches.items() if self.packs and not self.fresh else ():
                self.packs.fill(c, self.cache_image(s), folder)
            began = formats.now()
            start = self._runner(s)
            e = start(s, v, f"{work}/out", limits)
            if s.verify and e.why == "exit" and e.exit == 0:
                e2 = start(dataclasses.replace(s, run=s.verify), v, f"{work}/out", dataclasses.replace(limits, tmp=_fresh(limits.tmp)))
                e2.wall_s, e2.cpu_s, e2.left = e.wall_s + e2.wall_s, e.cpu_s + e2.cpu_s, e.left + e2.left
                if e2.why == "exit":
                    e2.note = "verify: the outside world is not what the step says it made"
                e = e2
            if e.why in ("signal", "exit") and not (e.why == "exit" and e.exit == 0) and self.stop.wait(GOING_S if _ended_by_others(e) else 0.2):
                e.why = "stopped"   # the machine, or the job this runs in, is being ended: that is no answer of the step
            spoiled = next((p for p, look in must.items() if _look(p) != look), "")
            bad_report, bad_outputs, outputs, report = "", "", [], {}
            try:
                report = formats.read_report(limits.report)
            except PipeError as err:
                bad_report = str(err)
            try:
                outputs = self._collect(s, f"{work}/out", e)
            except PipeError as err:
                bad_outputs = str(err)
            if e.left:
                with open(limits.log, "ab") as f:
                    f.write(f"\npipe: {e.left} processes were still there when the step had ended, and were ended\n".encode())
                if start is not run_step and e.why == "exit" and e.exit == 0:  # its outputs would be kept for good
                    bad_outputs = (f"{e.left} processes that it had started were still at work when it had ended, so an output may be half written: "
                                   "let the script wait for them or end them (their names are in the log)")
            verdict, message = judge(e, report, limits, bad_report, bad_outputs)
            for c, folder in limits.caches.items() if self.packs and not self.fresh and verdict == "PASS" else ():
                self.packs.keep(c, self.cache_image(s), folder)
            if e.note.startswith("verify") and verdict == "FAIL":
                message = f"{e.note} ({message})"
            if spoiled:
                self._halt("BROKEN", f"an input of {s.name} was written to")
                name = spoiled.removeprefix(f"{work}/").removeprefix(f"{self.run.path}/")
                verdict, message = "BROKEN", (f"it, or a step that ran beside it, wrote into an input ({name}): inputs are read only. The run ends "
                                              f"here, since other steps may have read that file; mend the step and start again")
            log, _ = self.store.put_file(limits.log)
            seen = self._seen(s, v) if view == "whole" and verdict == "PASS" else None
            return {"verdict": verdict, "exit": e.exit, "began": began, "wall_s": e.wall_s, "cpu_s": e.cpu_s, "peak_mb": e.peak_mb,
                    "ram_gb": round(ram, 2), "view": view, "message": message, "log": f"sha256:{log}", "outputs": outputs,
                    "report": report, "why": e.why, "seen": seen,
                    **({"checker": keys.checker(s.needs, os.environ.get("PATH", ""))} if keys.comparable(s) else {})}
        finally:
            make_away(work)

    def _env(self, s, cores, ram):
        env = {"PATH": os.environ.get("PATH", "/usr/bin:/bin"), "LANG": "C.UTF-8", "TZ": "UTC", "PIPE_STEP": s.name, "PIPE_CORES": str(cores), "PIPE_ALL_CORES": str(self.all_cores),
               "PIPE_MARK": f"{self.run.mark}-{os.urandom(6).hex()}",
               "PIPE_RAM_GB": f"{ram:g}", "CMAKE_BUILD_PARALLEL_LEVEL": str(cores), "CARGO_BUILD_JOBS": str(cores)}
        env.update({n: os.environ[n] for n in (*s.env, *s.private, *(LAB_ENV if s.kind == "lab" else ())) if n in os.environ})
        if "docker" in s.needs and self._docker_slice():
            env.update(PATH=f"{HERE}/shims:{env['PATH']}", PIPE_DOCKER_SLICE=self._docker_slice())
        if s.out:
            env["PIPE_OUT_PATTERNS"] = "\n".join(s.out)
        if s.name in self.lists:
            env["PIPE_AGAIN"] = self.lists[s.name]
        if s.stamp:
            env.update(PIPE_VERSION=self.tree.version(), PIPE_COMMIT=self.tree.commit, PIPE_DATE=str(self.tree.commit_time()))
        subs = self.tree.submodules(s.src)
        if subs:
            env["PIPE_SUBMODULES"] = json.dumps(subs, sort_keys=True)
        return env

    def _lay_view(self, t, view, to):
        """The step's read-only folders. Returns the View and {file: how it must still look afterwards}. The files are links that steps
        share, so what one of them writes in place is seen here by every step that read it, also by one that started later."""
        s, must = t.step, {}
        for p in s.src:
            if self.tree.files[p][0] == keys.SUBMODULE:
                self.tree.inside(p)  # raises if it is not here
        src = f"{to}/src"
        if view == "whole":
            src = self._whole()
            must.update({f"{src}/{p}": look for p, look in self.whole.items()})
        elif s.kind == "check" and self.alike[tuple(self.files[s.name])] > 1 and os.getuid():   # root writes into read-only folders unasked
            src, looks = self._view_of(tuple(self.files[s.name]))
            must.update(looks)
        else:
            link_all((f"{self.run.path}/src/{p}", f"{src}/{p}") for p in self.files[s.name])
            must.update({f"{src}/{p}": self.looks[p] for p in self.files[s.name]})
        if s.shard:
            os.makedirs(f"{to}/dep", exist_ok=True)
            with open(f"{to}/dep/{shards.TIMES}", "w", encoding="utf-8") as f:
                json.dump(dict(s.times), f)
        for name, paths in s.inputs:
            folder = self.folders[name]
            for p in (list(folder.files) if view == "whole" else paths):   # a list: a folder may grow while this goes on
                must[f"{to}/in/{name}/{p}"] = self._lay_input(folder, p, f"{to}/in/{name}/{p}")
                if view == "whole":
                    _unread(f"{to}/in/{name}/{p}")
        for d in s.deps:
            os.makedirs(f"{to}/dep/{d}", exist_ok=True)
            result = self.tasks[d].result if t.given is None else t.given[d]
            outputs = keys.taken(s, d, result)
            if not self.store.lay_out({**result, "outputs": outputs}, f"{to}/dep/{d}"):
                raise infra(f"an output of {d} is gone from the store or damaged: start the same command again and it is made anew")
            must.update({p: _look(p) for p in (f"{to}/dep/{d}/{o['path']}" for o in outputs)})
        read_only(to)
        return View(src, f"{to}/dep", f"{to}/in"), must

    def _lay_input(self, folder, path, to):
        """A file of an input folder: never the folder's own file, which a step could change, but a copy that this run makes once and links
        from then on. Returns how it looks."""
        source, copy = f"{folder.path}/{path}", f"{self.run.path}/in/{folder.name}/{path}"
        with self.laying:
            mine = self.copies.setdefault(copy, [threading.Lock(), None])
        with mine[0]:
            if mine[1] is None:
                os.makedirs(os.path.dirname(copy), exist_ok=True)
                if os.path.lexists(copy):  # from a try that went wrong half way
                    os.unlink(copy)
                if folder.files[path][0] == "link":
                    os.symlink(os.readlink(source), copy)
                else:
                    stores.copy(source, copy)
                    os.chmod(copy, 0o555 if folder.files[path][0] == "755" else 0o444)
                    os.utime(copy, ns=(time.time_ns(), folder.files[path][1][1]))
                if folder.changed([path]):
                    raise infra(f"{source} is not what it was when the run began: let nothing write into the folder, then start the same command again")
                mine[1] = _look(copy)
        link_all([(copy, to)])
        return mine[1]

    def _view_of(self, files):
        """One folder for all checks that see the same files. The native suites are four hundred with 17,000 files each: a folder for every one
        costs half a second of the engine's own time, more than some of them take. What a step puts into it is seen like a changed file."""
        with self.laying:
            if files not in self.views:
                path = f"{self.run.path}/views/{len(self.views) + 1}"
                make_away(path)   # from a try that went wrong half way
                link_all((f"{self.run.path}/src/{p}", f"{path}/{p}") for p in files)
                read_only(path)
                looks = {f"{path}/{p}": self.looks[p] for p in files}
                looks.update({b: _look(b) for b, _, _ in os.walk(path)})
                self.views[files] = path, looks
            return self.views[files]

    def _whole(self):
        """The whole repository, for the second run of a red step. Every file's read time is set back, so that afterwards the ones
        the step opened can be told. A submodule that is not checked out here is left out."""
        path = f"{self.run.path}/whole"
        with self.laying:
            if self.whole is None:
                make_away(path)
                found = self.tree.export(path, sorted(p for p in self.tree.files if self.tree.has(p)))
                read_only(path)
                self.whole = {p: _look(f"{path}/{p}") for p in found}
            for p in self.whole:
                _unread(f"{path}/{p}")
        return path

    def _seen(self, s, view):
        """Files of the whole view that were read and that the step does not declare. None where the disk does not note reads."""
        def read(path):
            was = os.lstat(path)
            return stat.S_ISREG(was.st_mode) and was.st_atime_ns != 0
        if not read(f"{view.src}/{s.run[0]}"):  # the script was read for certain
            return None
        declared = set(self.files[s.name])
        out = [p for p in self.whole if p not in declared and read(f"{view.src}/{p}")]
        for name, paths in s.inputs:
            whole = [os.path.relpath(os.path.join(b, n), f"{view.inputs}/{name}") for b, _, files in os.walk(f"{view.inputs}/{name}") for n in files]
            out += [f"{name}:{p}" for p in whole if p not in set(paths) and read(f"{view.inputs}/{name}/{p}")]
        return sorted(out)

    def _collect(self, s, out, ended):
        """The step's outputs into the store. A step that passed must have made exactly what it declares."""
        made = []
        for base, dirs, files in stores.open_walk(out):
            made += [os.path.relpath(os.path.join(base, n), out) for n in [*files, *(d for d in dirs if os.path.islink(os.path.join(base, d)))]]
        good = ended.why == "exit" and ended.exit == 0
        if not good:  # what a red step leaves is kept as far as it is declared
            rules = [graphs.pattern(p) for p in s.out]
            made = [p for p in made if any(r.fullmatch(p) for r in rules)]
        elif misnamed(s, made):
            raise PipeError(misnamed(s, made))
        outputs = []
        modes = {p: os.lstat(os.path.join(out, p)).st_mode for p in made}  # all first: two outputs may be one file, and storing the one changes it
        for p in sorted(made):
            full, mode = os.path.join(out, p), modes[p]
            if stat.S_ISLNK(mode):
                target = os.fsencode(os.readlink(full))
                if formats.link_leaves(p, os.readlink(full)):
                    raise PipeError(f"its output {p} is a link that leads out of its outputs, to {os.readlink(full)}")
                outputs.append({"path": p, "mode": "link", "sha256": self.store.put_bytes(target), "size": len(target)})
            elif stat.S_ISREG(mode):
                if not os.access(full, os.R_OK):
                    os.chmod(full, 0o644)
                sha, size = self.store.put_file(full)
                outputs.append({"path": p, "mode": "755" if mode & 0o111 else "644", "sha256": sha, "size": size})
            else:
                raise PipeError(f"its output {p} is neither a file nor a link")
        if good and unfit(s, outputs):
            raise PipeError(unfit(s, outputs))
        return outputs

    # ------------------------------------------------------------ after a try

    def _take_in(self, t, tried):
        """tried is None when it was away and nothing came of it: it is looked at again as if it had never gone."""
        if tried is None:
            t.state, t.away, t.grant, t.ready = "waiting", None, (0, 0.0), False
            return
        t.tries.append(tried)
        if self.alone is t:
            self.alone = None
        if self.cut.is_set() and not self.stop.is_set() and tried["verdict"] == "STOPPED":
            t.state = "skipped"
            self._unlock(t)
            self.run.journal.write("skip", step=t.step.name, because=[self.halt[1]])
            return
        what, *more = decide(t.step.kind, t.tries)
        if what == "again":  # kept before anything else: a red try must not be forgotten if the engine ends here
            self.run.keep_tries(t.step.name, t.key, t.tries)
        if self.stop.is_set() and (what == "again" or tried["verdict"] == "INFRA"):
            what, more = "end", ["STOPPED", "stopped"]
        if what == "again":
            view, message = more
            if tried["why"] == "memory":
                t.next = (view, t.next[1] * MORE_MEMORY)
                message += f"; again with {t.step.ram_gb * t.next[1]:g} GB"
            else:
                t.next = (view, t.next[1])
            t.state = "again" if "whole" in (view, tried["view"]) else "waiting"
            self.run.journal.write("again", step=t.step.name, verdict=tried["verdict"], message=message)
            self.say(f"{tried['verdict']:<7} {t.step.name}  {message}  (runs once more)")
            return
        self._finish(t, *more, tried)

    def _finish(self, t, verdict, message, tried=None):
        s = t.step
        if verdict == "FAIL" and t.tries and t.tries[-1]["verdict"] != "FAIL":  # the red try is the answer, not the one after it
            tried = next((x for x in t.tries if x["verdict"] == "FAIL"), tried)   # two own memory limits can also give FAIL
        tried = tried or self._no_try(t, "declared", s.ram_gb, message, verdict)
        report = tried["report"]
        before = self.store.result(s.name, t.key) if t.key else None
        if verdict == "PASS" and before and before["verdict"] in ("FAIL", "UNSURE"):  # a person started it again: not for this engine to judge, but to say
            message = f"{RED_BEFORE}: {before['verdict']}, {before['began']} on {before['machine']}"
        findings = list(report.get("findings", []))
        red = [tried, *(x for x in t.tries if x is not tried and x["verdict"] == "FAIL")]
        for f in [f for x in red[1:] for f in x["report"].get("findings", [])] if verdict in ("UNSURE", "FAIL") else ():
            if f not in findings:   # what one red try found and another did not is there all the same, and a person has to look at it
                findings.append(f)
        # whoever accepted these findings accepts nothing that was cut off before it could tell all, and no red try that says nothing
        told = list(findings) if all(x["why"] == "exit" and (x["exit"] or 0) < 128 and x["report"].get("findings") for x in red) else []
        image = tried.get("checker", "unsealed") if keys.comparable(s) else keys.image_of(s, self.machine.name)
        if keys.comparable(s) and verdict == "PASS":
            less = fewer(before, {"image": image, "tests": report.get("tests")})
            if less:
                verdict, message = "UNSURE", less
        tell = message and (verdict != "PASS" or message.startswith((RED_BEFORE, NO_ANSWER_BEFORE, LEFT_OUT)))
        if tell and not any(f["message"] == message for f in findings):
            findings = [{"message": message}, *findings]
        fields = {k: report[k] for k in formats.LAB_FIELDS if k in report}
        r = formats.new_result(
            step=s.name, key=t.key or "0" * 64, verdict=verdict, exit=tried["exit"], commit=self.tree.commit, tree=self.tree.tree,
            dirty=self.tree.dirty, machine=tried.get("machine", self.machine.name), image=image,
            seal="none" if image.startswith("unsealed") else "docker", began=tried["began"], wall_s=tried["wall_s"],
            cpu_s=tried["cpu_s"], peak_mb=tried["peak_mb"], outputs=tried["outputs"], tests=report.get("tests"),
            findings=findings, log=tried["log"], again=self.run.again(s.name),
            tries=[{k: x[k] for k in ("verdict", "exit", "began", "wall_s", "peak_mb", "ram_gb", "view", "message", "log", "outputs")}
                   for x in t.tries if x is not tried],
            **{"class": tried.get("class", self.machine.cls)}, **fields)
        if verdict != "STOPPED" and t.key:
            self.store.put_result(r)
        self.run.keep(r)
        t.state, t.result = "done", r
        self._unlock(t)
        self.run.journal.write("end", step=s.name, key=r["key"], verdict=verdict, wall_s=r["wall_s"], message=message)
        if verdict not in ("STOPPED", "INFRA"):
            self.run.forget_tries(s.name)
        self.say(f"{verdict:<7} {s.name}  {r['wall_s']:.1f} s" + (f"  {message}" if tell else "") +
                 (f"  (on {tried['machine']})" if "machine" in tried else ""))
        why = self.excuse(r, told) if verdict in ("FAIL", "UNSURE") else None
        if why:
            self.run.note_accept(s.name, r["key"], why["reason"], why["by"])
            self.say(f"accepted {s.name}: {why['reason']} ({why['by']})")
        self.after(s, "PASS" if self._passed(t) else verdict)
        self._gate(t)
        if self.far:
            self.far.passed(t)

    def _gate(self, t):
        if t.step.gate and not self._passed(t) and not self.keep_going and not self.halt:
            self._halt(t.result["verdict"], f"the gate {t.step.name} is {t.result['verdict']} (--keep-going goes on)")
            self.cut.set()

    def _halt(self, verdict, text):
        self.halt = (verdict, text)
        self.say(f"no new step is started: {text}")

    def _accepted(self):
        self.run.read_accepts()

    def _close(self, afterwards=None):
        for t in self.tasks.values():
            if t.state in ("waiting", "again") and not self.stop.is_set():
                if t.tries:  # its next try could not be started any more
                    last = t.tries[-1]
                    self._finish(t, *settle(t.tries, last["verdict"], f"{last['message']}; not run once more"), last)
                    continue
                bad = [d for d in t.step.deps if not self._passed(self.tasks[d])]
                self.run.journal.write("skip", step=t.step.name, because=bad or [self.halt[1] if self.halt else "not started"])
        if self.grows and not self.halt and not self.stop.is_set():
            try:
                self.grows.stages.unchanged()   # what was looked at is still what lies there
            except PipeError as e:
                self._halt(e.verdict, str(e))
        verdicts = ["PASS" if self._passed(t) else t.result["verdict"] for t in self.tasks.values() if t.state == "done"]
        if self.stop.is_set():
            verdicts.append("STOPPED")
        elif self.halt:
            verdicts.append(self.halt[0])
        if afterwards and not self.stop.is_set() and afterwards():
            verdicts.append("FAIL")
        verdict = formats.worst(verdicts)
        if self.grows and self.halt and verdict == "FAIL":
            verdict = self.halt[0]   # the files were not what the build said, or not all of them came: no answer about what it makes in the end
        open_ = [t.step.name for t in self.tasks.values() if t.state != "done" and not t.unasked] + [f"the stage {n}" for n in (self.grows.open if self.grows else ())]
        if verdict == "PASS" and open_:  # must not happen; if it does, it is not green
            verdict = "INFRA"
            self.say(f"pipe itself failed: it ended without a reason before {', '.join(open_[:5])}")
        self.run.journal.write("done", verdict=verdict, exit=formats.EXIT[verdict], wall_s=round(time.monotonic() - self.began, 1),
                               message=self.stopped_by)
        self.tidy_store()
        try:
            self.run.clear_work()
        except (OSError, PipeError) as e:
            self.say(f"left behind: {e}")
        return verdict

    def tidy_store(self):
        """Makes room in the store. What goes wrong with that changes no verdict."""
        try:
            self.store.trim()
        except (OSError, PipeError) as e:
            self.say(f"the store was not tidied: {e}")


def misnamed(step, paths, part=False):
    """What is wrong with the names of what a step made that passed, or "": it must have made exactly what it declares. part: these are only
    the files that another step takes of it (keys.part)."""
    rules = {p: graphs.pattern(p) for p in step.out}
    extra = [p for p in paths if not any(r.fullmatch(p) for r in rules.values())]
    if extra:
        return f"it left an output that its out does not name: {extra[0]}" + (f" (and {len(extra) - 1} more)" if extra[1:] else "")
    missing = [p for p, r in rules.items() if not part and not any(r.fullmatch(x) for x in paths)]
    return f"it ended well but made no file for its out {missing[0]!r}" if missing else ""


def unfit(step, outputs, part=False):
    """The same of outputs as a result lists them, which may come from a store or another machine; and a fetch brings what it names."""
    if step.kind == "fetch" and [o["sha256"] for o in outputs] != [step.sha256]:
        return f"it brought {', '.join(o['sha256'] for o in outputs) or 'nothing'}, not the one file with the SHA-256 it names ({step.sha256})"
    return misnamed(step, [o["path"] for o in outputs], part)


def link_all(pairs):
    made = set()
    for src, to in pairs:
        folder = os.path.dirname(to)
        if folder not in made:
            os.makedirs(folder, exist_ok=True)
            made.add(folder)
        os.link(src, to, follow_symlinks=False)


def read_only(folder):
    """No step makes or removes a file here. Folders only: the files in them are read only already, or not ours to change."""
    for base, _, _ in os.walk(folder):
        os.chmod(base, 0o555)


def _ended_by_others(e):
    """Did it end by a signal that a program does not get from its own faults?"""
    return e.signal in (signal.SIGTERM, signal.SIGKILL, signal.SIGHUP) or e.exit in (128 + signal.SIGTERM, 128 + signal.SIGKILL, 128 + signal.SIGHUP)


def _look(path):
    try:
        s = os.lstat(path)
        return s.st_size, s.st_mtime_ns, s.st_mode & ~stat.S_IWUSR   # u+w: a machine clears away an ended run, whose files are links too
    except FileNotFoundError:
        return None


def _unread(path):
    """Sets a file's read time to 1970."""
    s = os.lstat(path)
    if stat.S_ISREG(s.st_mode):
        os.utime(path, ns=(0, s.st_mtime_ns))


def _fresh(folder):
    make_away(folder)
    os.makedirs(folder)
    return folder


def make_away(path):
    """Removes a folder that has read-only folders in it."""
    if not os.path.lexists(path):
        return
    for _ in stores.open_walk(path):
        pass
    shutil.rmtree(path, ignore_errors=True)
    if os.path.lexists(path):
        raise infra(f"cannot remove {path}: does something still write there, or does a file in it belong to somebody else?")

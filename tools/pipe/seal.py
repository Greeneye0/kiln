# SPDX-License-Identifier: MIT
"""Runs a step in the build image with exactly the files it declares, no network, and limits of its own.

    seal = Seal(tree.files)                          # once per run; raises PipeError if the image is not here
    ended = seal.run_step(step, view, out, limits)   # in the place of execute.run_step, for a step of which sealed(step) is true
    digest()                                         # "image" in the key of such a step; needs no Docker
    end_left(mark)                                   # for who takes over a run: ends the containers that its killed engine left

A file that a step reads and does not declare is not there, so the step fails. Its name is known in two ways: from the
step's own words ("no such file"), which is a hint and goes into the log; and for certain when the engine runs the red step
once more with the whole repository in view: then every file it opens is noted, and what its src does not name is in
Ended.undeclared.

By hand, to look into a step: python3 tools/pipe/seal.py --help"""
import argparse
import collections
import fcntl
import functools
import json
import os
import re
import secrets
import shutil
import subprocess
import sys
import tempfile
import threading
import time

import execute
import runs
import slices
import supervise
from formats import SEALED_HOME, PipeError, infra

SEALED = ("build", "pack")
REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
FULL = 8 << 20           # a disk with less free than this is full
KILL_S = 60              # so long may Docker take to end a container, or to come back after it was started again
ASK_S = 20               # so long may it take for an answer
NAMES_SHOWN = 40         # in the log, of the files that a red step read and does not declare
NOT_THERE = re.compile(r"no such file|not found|cannot find|can't find|could not find|cannot open|can't open|could not open|couldn't read|"
                       r"couldn't open|does not exist|doesn't exist|unable to find", re.I)
WORD = re.compile(r"[\w@+.\-/]*[\w@+\-]")
OPENED = re.compile(r"(?:\) = \d+<|execve\(\")/k/(src|in)/([^>\"]+)[>\"]")


def sealed(step):
    """The steps that make something. Checks, labs and effects need machines, games or the outside world, a fetch the network; its one file is
    known by its SHA-256. `pipe fix` (the only build steps with `fix`) makes files for somebody's working tree, on a machine that may not
    have the image, and the check judges them. PIPE_SEAL=none: no step is sealed; what is built then counts only on this machine, and no
    effect gives it out. PIPE_SEAL=test, for the engine's tests with their made-up steps: the same, but effects run."""
    how = os.environ.get("PIPE_SEAL") or "auto"
    if how not in ("auto", "none", "test"):
        raise PipeError(f"PIPE_SEAL is {how!r}, must be auto or none")
    return step.kind in SEALED and not step.fix and how == "auto"


def images():
    """pipeline/image/image.py. Only when it is needed: a graph without a sealed step does without it."""
    if f"{REPO}/pipeline/image" not in sys.path:
        sys.path.insert(1, f"{REPO}/pipeline/image")
    import image
    return image


@functools.lru_cache(1)
def digest():
    """The digest of the image's contents, from pipeline/image/built.toml."""
    try:
        return images().pinned()["contents"]
    except images().ImageError as e:
        raise PipeError(str(e)) from None


def end_left(mark):
    """Ends every container of a run whose engine was killed; mark: the run's, with which PIPE_MARK begins. Returns those it could not
    end. They end by themselves too, when `docker run` goes; this is for the one that does not."""
    left = _end(f"label=kiln.run={mark}") if shutil.which("docker") else []
    return left or []  # none if Docker does not answer: then no step can be started, and Seal() says why


def _end(which, patient=False):
    """Ends and removes the containers that Docker's filter `which` names. Returns those that are left after KILL_S; None if Docker
    does not answer, with patient only after KILL_S."""
    until = time.monotonic() + KILL_S
    while True:
        code, said = _docker("ps", "--all", "--quiet", "--filter", which)
        left = said.split() if code == 0 else None
        if left == [] or time.monotonic() > until or (left is None and not patient):
            return left
        if left:
            _docker("rm", "--force", *left)
        else:
            time.sleep(0.5)


def _docker(*words):
    """(exit code, output) of a docker command, (None, "") if it hangs: Docker's service may, and the engine must not hang with it."""
    try:
        r = subprocess.run(["docker", *words], stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, timeout=ASK_S)
        return r.returncode, r.stdout
    except subprocess.TimeoutExpired:
        return None, ""


def _entry(path, files):
    """The path itself, or the folder above it that stands in files as one entry (a submodule), or ""."""
    while path and path not in files:
        path = path.rpartition("/")[0]
    return path


class Seal:
    def __init__(self, files=()):
        """files: every path of the repository, to tell a forgotten file from one that nobody has."""
        self.files = frozenset(files)
        self.ends = collections.defaultdict(list)
        for f in self.files:
            self.ends[f.rpartition("/")[2]].append(f)
        try:
            self.image, self.digest, self.versions = images().ready()
            self.held = images().hold(self.image)  # no other job removes it while this program lives
            self.parent = images().cgroup_parent()
        except images().ImageError as e:
            raise infra(str(e)) from None

    def run_step(self, step, view, out, limits):
        """graph.Step, View, an empty folder for outputs, Limits -> Ended. After it nothing the step started is alive."""
        if limits.net:
            raise PipeError(f"{step.name}: no step has a network in the build image. What comes from outside is a step of kind fetch")
        undeclared = self.files - set(step.src)
        whole = any(os.path.lexists(f"{view.src}/{p}") for p in undeclared)
        name = f"kiln-{re.sub('[^a-zA-Z0-9_.-]+', '-', step.name)[:60]}-{secrets.token_hex(6)}"
        end = f"{limits.tmp.rstrip('/')}.end"
        os.makedirs(end)
        # Locked as long as the container may live: here, and by `docker run`, which outlives this program until the container has ended.
        alive = os.open(limits.alive or os.devnull, os.O_RDWR | os.O_CREAT, 0o644)
        try:
            if limits.alive:
                fcntl.flock(alive, fcntl.LOCK_SH)
            with open(limits.log, "ab") as log:
                start, reached = log.tell(), runs.limits_reached()
                ended = self._watch(self._command(name, step, view, out, limits, end, trace=whole), name, end, out, limits, log, alive)
                ended = self._read(ended, end, limits, start)
                if ended.why == "memory" and self.parent and runs.limits_reached() > reached:   # not the step's limit, or not only
                    ended.why, ended.note = "machinery", supervise.NO_MEMORY
                if whole:
                    opened = self._opened(end, step, view, undeclared)
                    if ended.why == "exit" and ended.exit == 0:
                        ended.undeclared = tuple(sorted(opened))
                    elif opened:
                        names = sorted(opened)
                        more = f", and {len(names) - NAMES_SHOWN} more" if len(names) > NAMES_SHOWN else ""
                        log.write(f"\nseal: it also read, and does not declare: {', '.join(names[:NAMES_SHOWN])}{more}\n".encode())
                elif ended.exit:
                    for line in self._hints(limits.log, start, undeclared):
                        log.write(f"\nseal: {line}\n".encode())
            self._facts(end, limits.report)
            return ended
        finally:
            os.close(alive)
            shutil.rmtree(end, ignore_errors=True)

    # ------------------------------------------------------------ the container

    def _command(self, name, step, view, out, limits, end, trace):
        """What a step can notice is fixed by the image and by this function. The image is in the key, this is not: raise formats.KEY_SCHEMA
        when a path, a value or a limit changes here in a way that could change an output."""
        uid, gid = os.getuid(), os.getgid()
        with open(f"{end}/passwd", "w", encoding="ascii") as f:  # some tools refuse a user without a name
            f.write(f"root:x:0:0:root:/root:/bin/bash\n{'' if uid == 0 else f'kiln:x:{uid}:{gid}:kiln:{SEALED_HOME}:/bin/bash'}\n")
        env = {**limits.env, "HOME": SEALED_HOME, "TMPDIR": "/tmp", "PIPE_SRC": "/k/src", "PIPE_DEP": "/k/dep", "PIPE_IN": "/k/in",
               "PIPE_OUT": "/k/out", "PIPE_CACHE": "/k/cache", "PIPE_REPORT": "/k/end/report.json"}
        env.pop("PATH", None)  # the image's own
        env.pop("PIPE_ALL_CORES", None)  # of the machine: only for what steps outside the image share
        run = env.pop("PIPE_MARK", "").rpartition("-")[0]  # other in every try: it must not get into an output. The label carries it
        mounts = [(view.src, "/k/src", True), (view.dep, "/k/dep", True), (view.inputs, "/k/in", True), (out, "/k/out", False),
                  (limits.home, SEALED_HOME, False), (limits.tmp, "/tmp", False), (end, "/k/end", False), (f"{end}/passwd", "/etc/passwd", True),
                  *((folder, f"/k/cache/{c}", False) for c, folder in limits.caches.items())]
        memory = f"{max(16, int(limits.ram_gb * 1024))}m"
        cmd = ["docker", "run", "--rm", "--interactive", "--pull", "never", "--name", name,
               "--label", f"kiln.step={step.name}", "--label", f"kiln.run={run}", "--network", "none", "--hostname", "kiln",
               "--log-driver", "none", "--ulimit", "nofile=65536:65536", *self.parent,  # Docker's own number of open files differs between machines
               "--cpus", str(min(limits.cores, os.cpu_count())), "--memory", memory, "--memory-swap", memory,
               "--oom-score-adj", str(slices.step_score()),
               "--read-only", "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--user", f"{uid}:{gid}", "--workdir", "/k/src"]
        for source, to, readonly in mounts:
            if "," in source:
                raise infra(f"{source}: Docker cannot mount a path with a comma. Set PIPE_RUNS and PIPE_STORE to folders without one")
            cmd += ["--mount", f"type=bind,src={os.path.abspath(source)},dst={to}" + (",readonly" if readonly else "")]
        for k, v in env.items():
            cmd += ["--env", f"{k}={v}"]
        return [*cmd, self.image, *(["--trace"] if trace else []), f"/k/src/{step.run[0]}", *step.run[1:]]

    def _watch(self, cmd, name, end, out, limits, log, alive):
        """Runs the container to its end. Ended.why is "" if it ended by itself."""
        began, least = time.monotonic(), _free(out, limits.tmp)
        why, killed = "", 0.0
        # The container's first process ends when this pipe closes: with this program, however it dies.
        p = subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=log, stderr=log, pass_fds=(alive,), start_new_session=True)
        try:
            pause = 0.02
            while True:
                try:
                    p.wait(pause)
                    break
                except subprocess.TimeoutExpired:
                    pause = min(pause * 2, 0.25)
                now = time.monotonic()
                least = min(least, _free(out, limits.tmp))
                if not why:
                    why = "stopped" if limits.stop.is_set() else "limit" if now - began > limits.limit_s else ""
                    ordered = now
                if why and now - killed > 1:  # again each second: Docker may still be making it
                    _kill(name)
                    killed = now
                    if now - ordered > KILL_S:
                        p.kill()
                        p.wait()
                        return execute.Ended("machinery", None, wall_s=round(now - began, 3), note=f"Docker cannot end the container {name}")
        finally:
            p.stdin.close()
            if p.poll() is None:  # an exception went through here
                _kill(name)
                p.kill()
                p.wait()
        ended = execute.Ended(why, None, wall_s=round(time.monotonic() - began, 3))
        if not why and not os.path.exists(f"{end}/end.json"):
            ended.why = "machinery"
            ended.exit = p.returncode
            if _end(f"name=^/{name}$", patient=True) != []:  # perhaps only `docker run` is gone, or Docker is just being started again
                ended.note = f"Docker does not answer, and does not say whether the container {name} has ended"
        elif why:
            pass
        elif min(least, _free(out, limits.tmp)) < FULL:
            ended.why = "disk"
        return ended

    @staticmethod
    def _read(ended, end, limits, start):
        """What the container's first process wrote about the step goes into Ended."""
        try:
            with open(f"{end}/end.json", encoding="utf-8") as f:
                said = json.load(f)
        except FileNotFoundError:
            if ended.why == "machinery" and not ended.note:
                lines = [x for x in _tail(limits.log, start).splitlines() if x.strip()] or ["it said nothing"]
                last = [x for x in lines if ended.exit == 125 and x.startswith("docker: ")] or lines[-1:]
                ended.note = f"the container ended without an answer ({'killed from outside' if ended.exit == 137 else f'exit {ended.exit}'}): {last[0]}"
                ended.exit = None
            return ended
        if ended.why == "machinery" and not ended.note:
            ended.note = "`docker run` ended before the container it had started"
        ended.cpu_s, ended.peak_mb, ended.left = said["cpu_s"], said["peak_bytes"] >> 20, said["left"]
        if ended.why not in ("", "disk"):
            return ended
        if said["oom_kills"]:
            ended.why = "memory"
        elif ended.why == "disk":
            pass  # after an exit 0 too: many a tool does not notice that half of its output is missing
        elif said["signal"]:
            ended.why, ended.signal = "signal", said["signal"]
        else:
            ended.why, ended.exit = "exit", said["exit"]
        ended.note = said["message"]
        return ended

    # ------------------------------------------------------------ what it read

    @staticmethod
    def _opened(end, step, view, undeclared):
        """The files that the step opened or started and does not declare, from strace's lines; one of an input folder as NAME:path."""
        try:
            with open(f"{end}/trace.txt", encoding="utf-8", errors="replace") as f:
                found = {(where, os.path.normpath(p)) for line in f for where, p in OPENED.findall(line)}
        except FileNotFoundError:
            return set()
        out = {p for where, p in found if where == "src" and _entry(p, undeclared) and not os.path.isdir(f"{view.src}/{p}")}
        inputs = {name: set(paths) for name, paths in step.inputs}
        for name, _, p in (p.partition("/") for where, p in found if where == "in"):
            if p not in inputs.get(name, ()) and os.path.isfile(f"{view.inputs}/{name}/{p}"):
                out.add(f"{name}:{p}")
        return out

    def _hints(self, log, start, undeclared):
        """Lines of the log that miss a file which the repository has, in words: at most five."""
        out = []
        for line in _tail(log, start).splitlines():
            if len(out) == 5:
                break
            if not NOT_THERE.search(line):
                continue
            for word in WORD.findall(line):
                path = os.path.normpath(word.removeprefix("/k/src/"))
                entry = _entry(path, undeclared)
                if entry:
                    hint = f"it could not read {path}: the repository has {'it' if entry == path else entry}, the step does not declare it"
                elif "." in path and not path.startswith(("/", ".")):  # an include or a path from another folder
                    found = [f for f in self.ends.get(path.rpartition("/")[2], ()) if f in undeclared and f.endswith("/" + path)]
                    if not found:
                        continue
                    hint = f"it could not read {path}: the repository has {', '.join(sorted(found)[:3])}, which the step does not declare"
                else:
                    continue
                if hint not in out:
                    out.append(hint)
        return out[:5]

    def _facts(self, end, report):
        """The step's report, with the image's tools among its facts."""
        try:
            with open(f"{end}/report.json", "rb") as f:
                data = f.read()
        except FileNotFoundError:
            data = b""
        try:
            said = json.loads(data) if data.strip() else {}
            if isinstance(said, dict) and isinstance(said.setdefault("facts", {}), dict):
                said["facts"].setdefault("tools", self.versions)
                data = json.dumps(said).encode()
        except ValueError:
            pass  # the engine says what is wrong with it
        with open(report, "wb") as f:
            f.write(data)


def _kill(name):
    _docker("kill", name)


def _free(*folders):
    s = [os.statvfs(f) for f in folders]
    return min(x.f_bavail * x.f_frsize for x in s)


def _tail(path, start, most=1 << 18):
    with open(path, "rb") as f:
        size = f.seek(0, os.SEEK_END)
        f.seek(max(start, size - most))
        return f.read().decode(errors="replace")


# ---------------------------------------------------------------- by hand

def _repository():
    """Its files: git's list, or all that is there when this itself is a step and sees a folder without git."""
    r = subprocess.run(["git", "-C", REPO, "ls-files", "-z", "-co", "--exclude-standard"], capture_output=True, text=True)
    if r.returncode == 0:
        return [p for p in r.stdout.split("\0") if p]
    return [os.path.relpath(os.path.join(b, n), REPO) for b, _, names in os.walk(REPO) for n in names]


def by_hand(argv):
    """Runs a script of the repository sealed, with the files that the patterns name, and keeps its outputs."""
    import graph
    a = argparse.ArgumentParser(prog="seal.py", description=by_hand.__doc__, epilog="Exit: the script's own; 3 if it did not end by itself.")
    a.add_argument("--src", action="append", default=[], metavar="PATTERN", help="files it may read, as in steps.toml; the script itself is always there")
    a.add_argument("--whole", action="store_true", help="the whole repository in view: names the files it reads and --src does not name")
    a.add_argument("--dep", action="append", default=[], metavar="STEP=DIR", help="outputs of another step, as $PIPE_DEP/STEP")
    a.add_argument("--input", action="append", default=[], metavar="NAME=DIR", help="a folder, as $PIPE_IN/NAME")
    a.add_argument("--env", action="append", default=[], metavar="NAME=VALUE")
    a.add_argument("--out", metavar="DIR", help="where its outputs go (must not exist); without it they are only listed")
    a.add_argument("--report", metavar="FILE", help="where its report goes; without it, it is printed")
    a.add_argument("--cores", type=int, default=os.cpu_count())
    a.add_argument("--ram-gb", type=float, default=8)
    a.add_argument("--limit-s", type=float, default=3600)
    a.add_argument("run", nargs=argparse.REMAINDER, metavar="SCRIPT [ARG...]")
    o = a.parse_args(argv)
    if not o.run:
        a.error("which script?")
    files = {p for p in _repository() if os.path.lexists(f"{REPO}/{p}")}
    script = os.path.relpath(os.path.abspath(o.run[0]), REPO)
    if script not in files:
        a.error(f"{o.run[0]} is not a file of the repository {REPO}")
    rules = [graph.pattern(p) for p in o.src]
    src = sorted({script} | {f for f in files if any(r.fullmatch(f) for r in rules)})
    pairs = {k: [x.partition("=")[::2] for x in getattr(o, k)] for k in ("dep", "input", "env")}
    inputs = tuple((name, tuple(os.path.relpath(os.path.join(b, n), d) for b, _, names in os.walk(d) for n in names)) for name, d in pairs["input"])
    step = collections.namedtuple("ByHand", "name run src inputs kind")(f"hand-{os.path.basename(script)}", (script, *o.run[1:]), tuple(src),
                                                                        inputs, "build")
    seal = Seal(files)
    with tempfile.TemporaryDirectory(prefix="kiln-seal-", ignore_cleanup_errors=True) as tmp:
        for d in ("src", "dep", "in", "out", "tmp", "home"):
            os.mkdir(f"{tmp}/{d}")
        for p in files if o.whole else src:
            if os.path.isdir(f"{REPO}/{p}") and not os.path.islink(f"{REPO}/{p}"):
                continue  # git lists a submodule as one entry
            os.makedirs(os.path.dirname(f"{tmp}/src/{p}"), exist_ok=True)
            shutil.copy2(f"{REPO}/{p}", f"{tmp}/src/{p}", follow_symlinks=False)
        for kind, folder in (("dep", "dep"), ("input", "in")):
            for name, d in pairs[kind]:
                shutil.copytree(d, f"{tmp}/{folder}/{name}", symlinks=True)
        env = {"LANG": "C.UTF-8", "TZ": "UTC", "PIPE_STEP": step.name, "PIPE_CORES": str(o.cores), "PIPE_RAM_GB": f"{o.ram_gb:g}",
               "CMAKE_BUILD_PARALLEL_LEVEL": str(o.cores), "CARGO_BUILD_JOBS": str(o.cores), **dict(pairs["env"])}
        limits = execute.Limits(cores=o.cores, ram_gb=o.ram_gb, limit_s=o.limit_s, env=env, caches={}, log=f"{tmp}/log.txt", tmp=f"{tmp}/tmp",
                                home=f"{tmp}/home", report=f"{tmp}/report.json", stop=threading.Event())
        ended = seal.run_step(step, execute.View(f"{tmp}/src", f"{tmp}/dep", f"{tmp}/in"), f"{tmp}/out", limits)
        with open(limits.log, encoding="utf-8", errors="replace") as f:
            shutil.copyfileobj(f, sys.stdout)
        if o.report:
            shutil.copyfile(limits.report, o.report)
        else:
            with open(limits.report, encoding="utf-8") as f:
                print("report:", f.read())
        made = [os.path.relpath(os.path.join(b, n), f"{tmp}/out") for b, _, ns in os.walk(f"{tmp}/out") for n in ns]
        print("outputs:", *(sorted(made) or ["none"]), sep="\n  ")
        print(ended)
        if o.out:
            shutil.copytree(f"{tmp}/out", o.out, symlinks=True)
    return ended.exit if ended.why == "exit" else 3


if __name__ == "__main__":
    try:
        sys.exit(by_hand(sys.argv[1:]))
    except PipeError as e:
        print(f"seal: {e}", file=sys.stderr)
        sys.exit(3)

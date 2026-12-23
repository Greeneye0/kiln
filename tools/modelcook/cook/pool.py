# SPDX-License-Identifier: MIT
"""Several models or clips side by side: the jobs of a cook made by helper processes (helper.py), with the same result as one after the other. modelcook
hands them model steps (models() below), animcook the clips of a step (anicook/clips.py).

The cook stays the one that reads the recipe, keeps the order and writes: a helper is handed jobs, makes each one as the cook would and sends back what it
made. It writes nothing. A job a helper could not make, for any reason, is made by the cook itself in its turn, so an error is the one of the first that
fails, and a machine where no helper starts cooks one after the other.

A helper is started the same way on every system, as `python [-I] helper.py`, and shares nothing with the cook but its two pipes: what Windows does when it
starts a process, and what works with the Python the launcher brings.

How many (the cook's --jobs, or KILN_COOK_JOBS): 1 is none. A number above that is what the author or the server said. Without one (0) it is what this
machine can carry while it stays usable: at most half of its threads, no more than its free memory holds, one number for all cooks that run at once, and none
for a small mod. Helpers run at a lowered priority."""
import os
import pickle
import subprocess
import sys
import tempfile
import threading
from collections import Counter, deque
from pathlib import Path

HELPER = Path(__file__).resolve().parent / "helper.py"
SAME = None  # in a helper's answer, a blob that is the one it sent last: the looks of one mesh stay one object in the cook
PER_HELPER = 700 << 20   # the free memory each helper asks for
RESERVE = 1536 << 20     # and what is left free beside them, for the person at the machine
WORTH = 1 << 20          # bytes of source files under which a cook is done sooner than its helpers have started
CHUNK = 64               # a mesh with more looks than this may be shared out (a look of a made mesh costs a hundredth of making it)


# ---------------------------------------------------------------------------------------------------- how many ----

def threads():
    """The threads this process may run on."""
    try:
        return len(os.sched_getaffinity(0))
    except (AttributeError, OSError):
        return os.cpu_count() or 1


def free_memory():
    """The bytes of memory a program may still take without the machine swapping, or None when the system does not say."""
    try:
        if os.name == "nt":
            import ctypes

            class Status(ctypes.Structure):
                _fields_ = [("length", ctypes.c_uint32), ("load", ctypes.c_uint32)] + [(n, ctypes.c_uint64) for n in
                            ("total", "available", "total_page", "available_page", "total_virtual", "available_virtual", "available_extended")]
            s = Status(length=ctypes.sizeof(Status))
            return s.available if ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(s)) else None
        with open("/proc/meminfo", encoding="ascii") as f:
            for line in f:
                if line.startswith("MemAvailable:"):
                    return int(line.split()[1]) * 1024
    except (OSError, ValueError, AttributeError, ImportError):
        pass
    return None


class Slots:
    """This machine's places for helpers, half as many as it has threads, shared by every cook of this user that runs: one locked file for each. A lock
    goes with its process, so a cook that is killed leaves no place taken."""

    def __init__(self, folder=None, count=None):
        self.count = count if count is not None else max(1, threads() // 2)
        user = os.getuid() if hasattr(os, "getuid") else ""
        self.folder = Path(folder) if folder is not None else Path(tempfile.gettempdir()) / f"kiln-cook-slots{user}"
        self.held = []

    def take(self, wanted):
        """Up to `wanted` free places. -> how many were taken. Where places cannot be kept at all, `wanted` up to the machine's half."""
        wanted = min(wanted, self.count)
        try:
            self.folder.mkdir(mode=0o700, exist_ok=True)
            st = os.lstat(self.folder)
            if self.folder.is_symlink() or (hasattr(os, "getuid") and st.st_uid != os.getuid()):
                return wanted
            for i in range(self.count):
                if len(self.held) >= wanted:
                    break
                fd = os.open(self.folder / f"slot{i}", os.O_RDWR | os.O_CREAT | getattr(os, "O_NOFOLLOW", 0), 0o600)
                if _lock(fd):
                    self.held.append(fd)
                else:
                    os.close(fd)
        except OSError:
            return wanted
        return len(self.held)

    def release(self):
        for fd in self.held:
            os.close(fd)
        self.held = []


def _lock(fd):
    """Whether this file is now ours alone."""
    try:
        if os.name == "nt":
            import msvcrt
            msvcrt.locking(fd, msvcrt.LK_NBLCK, 1)
        else:
            import fcntl
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except OSError:
        return False
    return True


def setting(asked=None):
    """--jobs, else KILN_COOK_JOBS (for a cook that `kiln cook` or the launcher starts), else 0: as the machine carries. ValueError says what is wrong."""
    if asked is None:
        asked = os.environ.get("KILN_COOK_JOBS", "").strip() or 0
    try:
        n = int(asked)
    except ValueError:
        n = -1
    if n < 0:
        raise ValueError(f"KILN_COOK_JOBS {asked!r}: how many are made side by side (1: one after the other; 0: as the machine carries)")
    return n


def plan(jobs, most, source_bytes, slots=None):
    """How many helpers for a cook with `most` pieces of work that can run at once, made of `source_bytes` of sources, asked for with --jobs `jobs` (0: as
    the machine carries). -> (helpers, the Slots to give back or None). 0 helpers: the cook makes everything itself."""
    if jobs == 1 or most < 1:
        return 0, None
    if jobs > 1:
        return min(jobs, most), None
    if most < 2 or source_bytes < WORTH:
        return 0, None
    free = free_memory()
    wanted = 0 if free is None else min(threads() // 2, most, int((free - RESERVE) // PER_HELPER))
    if wanted < 2:
        return 0, None
    slots = slots or Slots()
    got = slots.take(wanted)
    if got < 2:
        slots.release()
        return 0, None
    return got, slots


# ---------------------------------------------------------------------------------------------------- the cook's side ----

def chunks(jobs, helpers):
    """The model steps [(args, kwargs, mesh id)], by their place in that list, as the pieces the helpers are handed: the steps of one mesh together, a mesh
    with many looks in as few pieces as keep the helpers busy; the pieces in the order of their first step, which is the order the cook asks in."""
    by_mesh = {}
    for n, (_, _, mesh) in enumerate(jobs):
        by_mesh.setdefault(mesh, []).append(n)
    most = max(CHUNK, -(-len(jobs) // max(1, helpers)))
    pieces = [steps[i:i + most] for steps in by_mesh.values() for i in range(0, len(steps), most)]
    return sorted(pieces)


def _say(line):
    print(line, file=sys.stderr, flush=True)


class Farm:
    """Helpers that make jobs; result(n) waits for the n-th of them. work: a function of a module, which a helper calls once with `context` for the
    function it then hands each piece to, and that yields one answer per job (None: the cook makes that one). pieces: the jobs, by their place in the
    list, as a helper is handed them. unpack(answer, state): what the cook makes of an answer, with a state of its own for each piece."""

    def __init__(self, work, context, jobs, pieces, helpers, slots=None, unpack=None, tool="modelcook", warn=None):
        self.jobs, self.slots, self.unpack, self.tool, self.warn = jobs, slots, unpack, tool, warn or _say
        self.opening = pickle.dumps((work, context), pickle.HIGHEST_PROTOCOL)  # raises when it cannot be handed over: then there are no helpers
        todo = list(pieces)
        self.todo = deque(todo)
        self.done = {}
        self.cond = threading.Condition()
        self.procs = []
        self.closed = False
        self.warned = False
        self.alive = min(helpers, len(todo))
        self.threads = [threading.Thread(target=self._drive, daemon=True) for _ in range(self.alive)]
        for th in self.threads:
            th.start()

    def _start(self):
        cmd = [sys.executable] + (["-I"] if sys.flags.isolated else []) + (["-B"] if sys.flags.dont_write_bytecode else []) + [str(HELPER)]
        low = getattr(subprocess, "BELOW_NORMAL_PRIORITY_CLASS", 0)  # Windows; elsewhere the helper lowers itself
        proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, **({"creationflags": low} if low else {}))
        with self.cond:
            self.procs.append(proc)
            if self.closed:
                proc.kill()
        return proc

    def _drive(self):
        """One helper: it is handed one piece after the other, until none is left or it fails."""
        piece = []
        try:
            proc = self._start()
            pickle.dump([str(p) for p in sys.path], proc.stdin)
            proc.stdin.write(self.opening)
            proc.stdin.flush()
            while True:
                with self.cond:
                    if self.closed or not self.todo:
                        return
                    piece = list(self.todo.popleft())
                pickle.dump([self.jobs[n] for n in piece], proc.stdin, pickle.HIGHEST_PROTOCOL)
                proc.stdin.flush()
                state = {}
                while piece:
                    made = pickle.load(proc.stdout)
                    if self.unpack:
                        made = self.unpack(made, state)
                    with self.cond:
                        self.done[piece.pop(0)] = made
                        self.cond.notify_all()
        except Exception as e:  # no helper, or one that died: its steps are made by the cook
            with self.cond:
                say = not (self.closed or self.warned)
                self.warned = True
            if say:
                self.warn(f"{self.tool}: a helper process failed ({type(e).__name__}: {e}): going on without it")
        finally:
            with self.cond:
                self.alive -= 1
                for n in piece:
                    self.done.setdefault(n, None)
                self.cond.notify_all()

    def result(self, n):
        """What a helper made of job n, or None when the cook has to make it itself."""
        with self.cond:
            while n not in self.done:
                if not self.alive:
                    return None
                self.cond.wait(0.5)  # not for good: Ctrl+C gets through on every system
            return self.done.pop(n)

    def close(self):
        """Every helper ends, whatever it is doing: it writes no file, so nothing is left half done."""
        with self.cond:
            self.closed = True
            procs = list(self.procs)
        for proc in procs:
            proc.kill()
        for th in self.threads:
            th.join(10)
        for proc in procs:
            proc.wait()
            for pipe in (proc.stdin, proc.stdout):
                try:
                    pipe.close()
                except OSError:
                    pass
        if self.slots:
            self.slots.release()


def start(work, context, jobs, wanted, source_bytes, pieces=None, unpack=None, tool="modelcook", warn=None):
    """A Farm for these jobs when --jobs `wanted` and this machine call for one, else None. pieces: by default every job alone."""
    pieces = pieces if pieces is not None else [[n] for n in range(len(jobs))]
    helpers, slots = plan(wanted, len(pieces), source_bytes)
    if not helpers:
        return None
    try:
        return Farm(work, context, jobs, pieces, helpers, slots, unpack, tool, warn)
    except Exception as e:  # e.g. a game reader that cannot be pickled, or no thread to start
        if slots:
            slots.release()
        (warn or _say)(f"{tool}: no helper processes ({type(e).__name__}: {e}): one after the other")
        return None


def start_models(k, t, jobs, wanted, source_bytes, warn=None):
    """start() for model steps: jobs [(args, kwargs, mesh id)] of steps.model, in step order."""
    return start(models, (k, t), jobs, wanted, source_bytes, pieces=chunks(jobs, max(1, threads() // 2)) if jobs else [], unpack=_whole_blobs, warn=warn)


def _whole_blobs(answer, state):
    """A model step's answer with every blob in it: a helper sends a blob it sent before for the same piece as SAME."""
    if answer is not None:
        files = answer[0]
        for name, data in files.items():
            if name.endswith(".blob"):
                if data is SAME:
                    files[name] = state["blob"]
                else:
                    state["blob"] = data
    return answer


# ---------------------------------------------------------------------------------------------------- the helper's side ----

def serve(messages, out):
    """A helper's work: `messages` gives the opening (what to do, and with what), then the pieces; `out` takes one answer for each job."""
    work, context = messages()
    piece = work(context)
    while True:
        for answer in piece(messages()):
            out.write(pickle.dumps(answer, pickle.HIGHEST_PROTOCOL))
            out.flush()


def models(game):
    """A helper's work on model steps: each made as the cook would, the looks of one mesh from one (reuse.Shared)."""
    from . import steps as S
    from .reuse import Shared
    k, t = game
    shared = Shared(())

    def piece(jobs):
        shared.left.update(mesh for _, _, mesh in jobs)
        last = None
        for args, kwargs, mesh in jobs:
            try:
                files, entries, report = S.model(k, t, *args, shared=shared, mesh=mesh, **kwargs)
                for name, data in files.items():
                    if name.endswith(".blob"):
                        if data is last:
                            files[name] = SAME
                        else:
                            last = data
                answer = files, entries, report
            except Exception:  # the cook makes this step itself, and says what is wrong as it always does
                answer = None
                last = None  # the cook got nothing: the next blob goes in full
            shared.used(mesh)
            yield answer

    return piece

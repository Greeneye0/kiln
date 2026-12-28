# SPDX-License-Identifier: MIT
"""Several models or clips side by side: the jobs of a cook made by helper processes (helper.py), with the same result as one after the other. modelcook
hands them model steps (models() below), animcook the clips of a step (anicook/clips.py).

The cook stays the one that reads the recipe, keeps the order and writes: a helper is handed jobs, makes each one as the cook would and sends back what it
made. It writes nothing. A job a helper could not make, for any reason, is made by the cook itself in its turn, so an error is the one of the first that
fails, and a machine where no helper starts cooks one after the other.

A helper is started the same way on every system, as `python [-I] helper.py`, and shares nothing with the cook but its two pipes: what Windows does when it
starts a process, and what works with the Python the launcher brings.

A helper may hang (a virus scanner that holds it, a machine out of memory): the cook waits STUCK seconds for one answer, ends that helper and makes the job
itself. No cook waits for ever.

How many (the cook's --jobs, or KILN_COOK_JOBS): 1 is none. A number above that is what the author or the server said. Without one (0) it is what this
machine can carry while it stays usable: at most half of its threads, no more than its free memory holds, one number for all cooks that run at once, and none
for a small mod. Helpers run at a lowered priority."""
import os
import pickle
import subprocess
import sys
import tempfile
import threading
import time
from collections import deque
from pathlib import Path, PurePosixPath

from kfc.adding import sum  # match Python 3.14 float rounding across 3.10+

from . import places as P

HELPER = Path(__file__).resolve().parent / "helper.py"
SAME = None  # in a helper's answer, a blob that is the one it sent last: the looks of one mesh stay one object in the cook
PER_HELPER = 700 << 20   # the free memory each helper asks for, at least
PER_BYTE = 60            # and for each byte of numbers in the largest mesh one is handed (a vertex is a few hundred bytes in Python): 45 measured
RESERVE = 1536 << 20     # and what is left free beside them, for the person at the machine
WORTH = 1 << 20          # bytes of source files under which a cook is done sooner than its helpers have started
STUCK = 240.0            # seconds the cook waits for one answer; the launcher ends a cook that says nothing for 600
CHUNK = 64               # a mesh with more looks than this may be shared out (a look of a made mesh costs a hundredth of making it)


# ---------------------------------------------------------------------------------------------------- how many ----

def _read(file):
    try:
        with open(file, encoding="ascii") as f:
            return f.read()
    except (OSError, ValueError):
        return ""


def _number(text):
    try:
        return int(text)
    except ValueError:
        return None  # not there, or "max"


def _groups(controller, root="/sys/fs/cgroup", of="/proc/self/cgroup"):
    """The control groups of Linux this process is in, inner first: a container's limits are written there, while /proc and the thread count are the whole
    machine's. A game server in a container is where that matters: too many helpers there, and the system ends the largest process, the server."""
    out = []
    for line in _read(of).splitlines():
        _, _, rest = line.partition(":")
        names, _, path = rest.partition(":")
        if names and controller not in names.split(","):
            continue
        at = PurePosixPath(path.lstrip("/"))
        out += [Path(root, controller if names else "", x) for x in (at, *at.parents)]
    return out


def _group_threads(groups):
    """How many threads' worth of time the control groups allow, or None."""
    out = []
    for g in groups:
        quota, _, period = _read(g / "cpu.max").strip().partition(" ")
        quota, period = _number(quota or _read(g / "cpu.cfs_quota_us")), _number(period or _read(g / "cpu.cfs_period_us"))
        if quota and period and quota > 0 and period > 0:
            out.append(max(1, quota // period))
    return min(out, default=None)


def _group_memory(groups):
    """The bytes the control groups still allow, or None. What they hold of files is let go when it is needed."""
    out = []
    for g in groups:
        limits = [x for x in (_number(_read(g / f)) for f in ("memory.max", "memory.high", "memory.limit_in_bytes")) if x is not None]
        used = _number(_read(g / "memory.current") or _read(g / "memory.usage_in_bytes"))
        if limits and used is not None:
            stat = dict(x.split(" ", 1) for x in _read(g / "memory.stat").splitlines() if " " in x)
            files = sum(_number(stat.get(x, "0")) or 0 for x in ("inactive_file", "active_file"))
            out.append(max(0, min(limits) - max(0, used - files)))
    return min(out, default=None)


def threads():
    """The threads this process may run on."""
    try:
        n = len(os.sched_getaffinity(0))
    except (AttributeError, OSError):
        n = os.cpu_count() or 1
    return min(n, _group_threads(_groups("cpu")) or n)


def free_memory():
    """The bytes of memory a program may still take without the machine swapping, or None when the system does not say."""
    try:
        if os.name == "nt":
            import ctypes

            class Status(ctypes.Structure):
                _fields_ = [("length", ctypes.c_uint32), ("load", ctypes.c_uint32)] + [(n, ctypes.c_uint64) for n in
                            ("total", "available", "total_page", "available_page", "total_virtual", "available_virtual", "available_extended")]
            s = Status(length=ctypes.sizeof(Status))
            if not ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(s)):
                return None
            return min(s.available, s.available_page)  # what Windows still promises can be less than what is free: a small page file, a game running
        if sys.platform == "darwin":
            return P._darwin_free_memory()
        with open("/proc/meminfo", encoding="ascii") as f:
            for line in f:
                if line.startswith("MemAvailable:"):
                    free = int(line.split()[1]) * 1024
                    allowed = _group_memory(_groups("memory"))
                    return free if allowed is None else min(free, allowed)
    except (OSError, ValueError, AttributeError, ImportError):
        pass
    return None


class Slots:
    """This machine's places for helpers, half as many as it has threads (all but one at Play), shared by every cook
    of this user that runs: one locked file for each. A lock goes with its process, so a cook that is killed leaves no
    place taken."""

    def __init__(self, folder=None, count=None):
        self.folder = P.default_folder(folder)
        self.count = count if count is not None else P.cap_for(threads(), P.is_play(self.folder), False)
        self.held = []

    def take(self, wanted):
        """Up to `wanted` free places. -> how many were taken. Where places cannot be kept at all, `wanted` up to the machine's cap."""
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
    return P.lock_ex(fd)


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


def plan(jobs, most, source_bytes, slots=None, each=PER_HELPER):
    """How many helpers for a cook with `most` pieces of work that can run at once, made of `source_bytes` of sources, asked for with --jobs `jobs` (0: as
    the machine carries). each: the memory one takes. -> (helpers, the Slots to give back or None). 0 helpers: the cook makes everything itself."""
    if jobs == 1 or most < 1:
        return 0, None
    if jobs > 1:
        return min(jobs, most), None
    if most < 2 or source_bytes < WORTH:
        return 0, None
    free = free_memory()
    play = P.is_play(slots.folder if slots is not None else None)
    cap = P.cap_for(threads(), play, False)
    wanted = 0 if free is None else min(cap, most, int((free - RESERVE) // max(each, PER_HELPER)))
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
    try:
        print(line, file=sys.stderr, flush=True)
    except UnicodeEncodeError:  # a path or a message of Windows in letters its console hasn't got
        print(line.encode("ascii", "replace").decode("ascii"), file=sys.stderr, flush=True)


class Farm:
    """Helpers that make jobs; result(n) waits for the n-th of them. work: a function of a module, which a helper calls once with `context` for the
    function it then hands each piece to, and that yields one answer per job (None: the cook makes that one). pieces: the jobs, by their place in the
    list, as a helper is handed them. unpack(answer, state): what the cook makes of an answer, with a state of its own for each piece.

    When `places` (a `places.Places`) is given, helpers ask for more places and yield excess ones between two pieces, and
    a cook that started with zero free places gets helpers as places free up."""

    def __init__(self, work, context, jobs, pieces, helpers, slots=None, unpack=None, tool="modelcook", warn=None, places=None, initial_fds=None, parent_works=False):
        self.parent_works = parent_works
        self.jobs, self.slots, self.unpack, self.tool, self.warn, self.places = jobs, slots, unpack, tool, warn or _say, places
        self.opening = pickle.dumps((work, context), pickle.HIGHEST_PROTOCOL)  # raises when it cannot be handed over: then there are no helpers
        todo = list(pieces)
        self.todo = deque(todo)
        self.done = {}
        self.at = {}  # job -> the helper that was handed it
        self.cond = threading.Condition()
        self.procs = []
        self.closed = False  # no helper is handed anything more
        self.warned = False
        self.alive = 0
        self.warmed = 0
        self.threads = []
        self._last_grow = 0.0
        self._last_play = places.is_play(force=True) if places is not None else False
        if initial_fds is not None:
            for fd in initial_fds[:len(todo)]:
                if not self._spawn(fd):
                    if places is not None:
                        places.release_one(fd)
                    break
            for fd in initial_fds[len(todo):]:
                if places is not None:
                    places.release_one(fd)
            self._update_waiting_locked()
        else:
            for _ in range(min(helpers, len(todo))):
                if not self._spawn(None):
                    break

    def _spawn(self, slot_fd):
        """Starts one helper driver thread (owns `slot_fd` if given). Returns False if closed or the OS refuses a thread."""
        th = threading.Thread(target=self._drive, args=(slot_fd,), daemon=True)
        with self.cond:
            if self.closed:
                return False
            self.alive += 1
            self.threads.append(th)
        try:
            th.start()
        except RuntimeError:  # the system gives no more threads: as many helpers as there are
            with self.cond:
                self.alive -= 1
                if th in self.threads:
                    self.threads.remove(th)
            return False
        return True

    def _start(self):
        cmd = [sys.executable] + (["-I"] if sys.flags.isolated else []) + (["-X", "utf8"] if sys.flags.utf8_mode else []) + (["-B"] if sys.flags.dont_write_bytecode else []) + [str(HELPER)]
        play = self.places.is_play() if self.places is not None else P.is_play()
        kw = {}
        if os.name == "nt":
            low = 0 if play else getattr(subprocess, "BELOW_NORMAL_PRIORITY_CLASS", 0)
            kw["creationflags"] = 0x08000000 | low
        elif play:
            kw["env"] = dict(os.environ, **{P.ENV_PLAY: "1"})
        proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, **kw)
        with self.cond:
            self.procs.append(proc)
            if self.closed:
                proc.kill()
        return proc

    def _update_waiting_locked(self):
        """With self.cond held: marks `wait` while we have queued work, memory fits, and we hold fewer than our fair share."""
        if self.places is None:
            return
        if self.closed or not self.todo:
            self.places.set_waiting(False)
            return
        pending = max(0, self.alive - self.warmed)
        want = min(len(self.todo) + self.alive, self.places.fair_share())
        need_peer = self.alive < want and self.places._memory_slots(pending_warmup=pending) > 0
        self.places.set_waiting(need_peer)

    def _grow(self, force=False):
        """Asks `self.places` for newly freed places (and updates Windows helper priority if Play started)."""
        if self.places is None:
            return
        now = time.monotonic()
        with self.cond:
            if self.closed:
                self.places.set_waiting(False)
                return
            todo_len = len(self.todo)
            if not todo_len and os.name != "nt":
                self.places.set_waiting(False)
                return
            if not force and self.alive > 0 and now - self._last_grow < 0.1:
                return
            self._last_grow = now
            alive = self.alive
            pending = max(0, alive - self.warmed)
            procs = list(self.procs)
        play = self.places.is_play(force=force)
        if play != self._last_play:
            self._last_play = play
            if os.name == "nt":
                for proc in procs:
                    if proc.poll() is None:
                        P.set_priority(proc, play)
        if not todo_len:
            self.places.set_waiting(False)
            return
        new_fds = self.places.take_more(todo_len + alive, pending_warmup=pending, force_play=force)
        for fd in new_fds:
            with self.cond:
                still_need = not self.closed and bool(self.todo)
            if not still_need or not self._spawn(fd):
                self.places.release_one(fd)
        with self.cond:
            self._update_waiting_locked()

    def _drop_todo_locked(self, n):
        """With self.cond held: removes job `n` from `self.todo` when the cook makes `n` itself."""
        for i, pc in enumerate(self.todo):
            if n in pc:
                pc.remove(n)
                if not pc:
                    del self.todo[i]
                return

    def _retire_proc(self, proc):
        if proc is None:
            return
        try:
            if proc.stdin:
                proc.stdin.close()
        except OSError:
            pass
        try:
            proc.wait(timeout=2.0)
        except subprocess.TimeoutExpired:
            try:
                proc.kill()
                proc.wait(timeout=2.0)
            except (OSError, subprocess.SubprocessError):
                pass
        for pipe in (proc.stdin, proc.stdout):
            if pipe:
                try:
                    pipe.close()
                except OSError:
                    pass

    def _drive(self, slot_fd=None):
        """One helper: it is handed one piece after the other, until none is left, `places` asks it back, or it fails."""
        piece = []
        proc = None
        is_warm = False
        try:
            proc = self._start()
            pickle.dump([str(p) for p in sys.path], proc.stdin)
            proc.stdin.write(self.opening)
            proc.stdin.flush()
            while True:
                with self.cond:
                    if self.closed or not self.todo:
                        return
                    todo_len = len(self.todo)
                if self.places is not None and slot_fd is not None and is_warm:
                    if self.places.should_yield(slot_fd, todo_len):
                        return
                with self.cond:
                    if self.closed or not self.todo:
                        return
                    piece = list(self.todo.popleft())
                    self.at.update(dict.fromkeys(piece, proc))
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
                if not is_warm:
                    is_warm = True
                    with self.cond:
                        self.warmed += 1
                if self.places is not None:
                    self._grow()
        except Exception as e:  # no helper, or one that died: its steps are made by the cook
            with self.cond:
                say = not (self.closed or self.warned)
                self.warned = True
            if say:
                self.warn(f"{self.tool}: a helper process failed ({type(e).__name__}: {e}): going on without it")
        finally:
            if slot_fd is not None:
                self._retire_proc(proc)
            with self.cond:
                if slot_fd is not None and proc in self.procs:
                    self.procs.remove(proc)
                self.alive -= 1
                if is_warm:
                    self.warmed = max(0, self.warmed - 1)
                for n in piece:
                    self.done.setdefault(n, None)
                self.cond.notify_all()
            if self.places is not None and slot_fd is not None:
                self.places.release_one(slot_fd)
            with self.cond:
                self._update_waiting_locked()

    def result(self, n):
        """What a helper made of job n, or None when the cook has to make it itself. A helper that does not answer for STUCK seconds is ended; when that
        does not help either, all are."""
        if self.places is not None:
            self._grow(force=self.alive == 0)
        with self.cond:
            waited, ended = 0.0, False
            while n not in self.done:
                # A server already holds one place for the recipe. Use it for the next unclaimed
                # clip instead of idling while the helpers use the additional places.
                if not self.alive or self.closed or (self.parent_works and n not in self.at):
                    self._drop_todo_locked(n)
                    self._update_waiting_locked()
                    return None
                t = time.monotonic()
                self.cond.wait(0.5)  # not for good: Ctrl+C gets through on every system
                waited += min(time.monotonic() - t, 1.0)  # a machine that slept has not waited
                if n not in self.done and self.places is not None and not self.closed and (self.todo or os.name == "nt"):
                    self.cond.release()
                    try:
                        self._grow()
                    finally:
                        self.cond.acquire()
                if n in self.done or waited < (10.0 if ended else STUCK):
                    continue
                proc = self.at.get(n)
                self.warned = True
                if proc is not None and not ended:
                    self.warn(f"{self.tool}: a helper process did not answer for {STUCK:.0f} seconds: going on without it")
                    proc.kill()
                    waited, ended = 0.0, True
                else:  # none of them was free for this job in all that time, or one does not even end
                    self.warn(f"{self.tool}: the helper processes do not answer: one after the other from here")
                    self._end()
                    return None
            return self.done.pop(n)

    def _end(self):
        """With self.cond held: no helper gets anything more, and those that run are ended."""
        self.closed = True
        for proc in self.procs:
            proc.kill()

    def close(self):
        """Every helper ends, whatever it is doing: it writes no file, so nothing is left half done. Waits for them, but not for ever."""
        with self.cond:
            self._end()
            procs = list(self.procs)
            threads_list = list(self.threads)
        until = time.monotonic() + 10
        ended = True
        for th in threads_list:
            th.join(max(0.0, until - time.monotonic()))
            ended = ended and not th.is_alive()
        for proc in procs:
            try:
                proc.wait(max(0.1, until - time.monotonic()))
            except subprocess.TimeoutExpired:
                ended = False
        if ended:  # a pipe someone still reads cannot be closed; it goes with this process
            for proc in procs:
                for pipe in (proc.stdin, proc.stdout):
                    try:
                        pipe.close()
                    except OSError:
                        pass
        if self.slots:
            self.slots.release()
        if self.places:
            self.places.close()


def start(work, context, jobs, wanted, source_bytes, pieces=None, unpack=None, tool="modelcook", warn=None, each=PER_HELPER, folder=None,
          alongside=False):
    """A Farm for these jobs when --jobs `wanted` and this machine call for one, else None. pieces: by default every job alone. each: the memory one
    helper takes, if that is more than PER_HELPER."""
    pieces = pieces if pieces is not None else [[n] for n in range(len(jobs))]
    if wanted == 1 or len(pieces) < 1:
        return None
    server = os.environ.get("KILN_SERVER_COOK") == "1"
    thread_count = threads
    if server:
        # The host reserves a slot and puts the whole process tree in one memory job. Only
        # independent clips can share this job. Keep one full worker allowance for the parent.
        if tool != "animcook" or len(pieces) < 2 or source_bytes < WORTH:
            return None
        limit = int(os.environ.get("KILN_SERVER_JOB_BYTES", "0")) // max(each, PER_HELPER)
        if limit < 2:
            return None
        wanted, alongside = min(wanted or limit, limit), True
        # The parent consumes in recipe order. Start helpers at the other end of each small group,
        # so they rarely claim the very next clip and leave the parent waiting for it.
        pieces = [p for i in range(0, len(pieces), 8) for p in reversed(pieces[i:i + 8])]
        host_threads = int(os.environ.get("KILN_SERVER_THREADS", "1"))
        def thread_count():
            return min(threads(), host_threads)
    if wanted > 1 and not alongside:
        helpers = min(wanted, len(pieces))
        try:
            return Farm(work, context, jobs, pieces, helpers, None, unpack, tool, warn)
        except Exception as e:
            (warn or _say)(f"{tool}: no helper processes ({type(e).__name__}: {e}): one after the other")
            return None
    if not wanted and (len(pieces) < 2 or source_bytes < WORTH):
        return None
    if thread_count() <= 2 or free_memory() is None:
        return None
    pl = P.Places(folder=folder, each=each, threads_fn=thread_count, free_memory_fn=free_memory, alongside=wanted if alongside else None)
    fds = pl.take_more(len(pieces), force_play=True)
    if len(fds) == 1 and pl.active_peers() == 1 and pl._memory_slots() < 2:
        pl.close()
        return None
    # Even when 0 places are free right now (another cook holds them), keep the Farm with `pl` so it asks again
    # between pieces and takes places as soon as they become free.
    try:
        return Farm(work, context, jobs, pieces, len(fds), None, unpack, tool, warn, places=pl, initial_fds=fds, parent_works=server)
    except Exception as e:  # e.g. a game reader that cannot be pickled, or no thread to start
        pl.close()
        (warn or _say)(f"{tool}: no helper processes ({type(e).__name__}: {e}): one after the other")
        return None


def start_models(k, t, jobs, wanted, mesh_bytes, warn=None, alongside=None):
    """start() for model steps: jobs [(args, kwargs, mesh id)] of steps.model, in step order. mesh_bytes: {glTF file: the bytes of numbers in it}."""
    if not jobs or wanted == 1:
        return None
    largest = max(sum(mesh_bytes.get(f, 0) for f in args[0]) for args, _, _ in jobs)
    each = (100 << 20) + PER_BYTE * largest
    if alongside:
        each = max(each, alongside.each)
    return start(models, (k, t), jobs, wanted, sum(mesh_bytes.values()), pieces=chunks(jobs, wanted or P.target_threads(threads_fn=threads)), unpack=_whole_blobs, warn=warn,
                 each=each, alongside=bool(alongside))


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
    """A helper's work on model steps: each made as the cook would, the looks of one mesh from one (reuse.Shared). An answer is what steps.model returns, and
    the files it adds to `sources`."""
    from . import steps as S
    from .reuse import Shared
    k, t = game
    shared = Shared(())

    def piece(jobs):
        shared.left.update(mesh for _, _, mesh in jobs)
        last = None
        for args, kwargs, mesh in jobs:
            try:
                read = set()
                files, entries, report = S.model(k, t, *args, shared=shared, mesh=mesh, sources=read, **kwargs)
                for name, data in files.items():
                    if name.endswith(".blob"):
                        if data is last:
                            files[name] = SAME
                        else:
                            last = data
                answer = files, entries, report, read
            except Exception:  # the cook makes this step itself, and says what is wrong as it always does
                answer = None
                last = None  # the cook got nothing: the next blob goes in full
            shared.used(mesh)
            yield answer

    return piece

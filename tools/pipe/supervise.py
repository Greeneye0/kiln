# SPDX-License-Identifier: MIT
"""Starts one command, watches its limits, and ends everything it started: also what called setsid, or was left behind by a
parent that ended. execute.run_step starts it, once per step, inside a systemd scope where there is one.

It is two processes: the watcher, which starts the command, and its parent, the keeper, which only waits. If somebody kills the
watcher, what it can no longer end falls to the keeper, which ends it and answers in its place.

stdin:  one line of JSON (the task), then silence. When stdin closes, the engine is gone or wants the step ended.
stdout: one line of JSON (how it ended), after nothing of the step is alive any more.
"""
import ctypes
import fcntl
import json
import os
import select
import signal
import subprocess
import sys
import time

PR_SET_CHILD_SUBREAPER = 36
PAGE = os.sysconf("SC_PAGE_SIZE")
GRACE_S = 0.5            # for helpers that end by themselves right after the command, a `tee` for example
FULL = 8 << 20           # a disk with less free than this is full
STOOD_S = 2.0            # longer than this between two looks: everything here stood still (a frozen scope, a machine asleep)
NO_MEMORY = "the kernel ended a process of it: the whole machine, or the job that pipe runs in, had no memory left"


def subreaper():
    """Orphans below this process become its children instead of init's, so they can be found and ended."""
    libc = ctypes.CDLL(None, use_errno=True)
    if libc.prctl(PR_SET_CHILD_SUBREAPER, 1, 0, 0, 0):
        raise OSError(ctypes.get_errno(), "prctl(PR_SET_CHILD_SUBREAPER)")


def processes():
    """{pid: (parent, start time)} of everything on the machine that this user may see."""
    out = {}
    for name in os.listdir("/proc"):
        if name.isdigit():
            try:
                with open(f"/proc/{name}/stat", "rb") as f:
                    rest = f.read().rpartition(b")")[2].split()
            except OSError:
                continue
            if rest[0] != b"Z" or int(rest[17]) > 1:  # with threads left it lives on, though its first one has ended
                out[int(name)] = (int(rest[1]), int(rest[19]))
    return out


def below(root):
    """{pid: start time} of all living descendants of a process."""
    all_, children = processes(), {}
    for pid, (parent, _) in all_.items():
        children.setdefault(parent, []).append(pid)
    out, todo = {}, [root]
    while todo:
        for pid in children.get(todo.pop(), ()):
            if pid not in out:
                out[pid] = all_[pid][1]
                todo.append(pid)
    return out


def end(pid, started):
    """SIGKILL, unless the number belongs to another process by now."""
    try:
        fd = os.pidfd_open(pid)
    except ProcessLookupError:
        return
    try:
        with open(f"/proc/{pid}/stat", "rb") as f:
            if int(f.read().rpartition(b")")[2].split()[19]) == started:
                signal.pidfd_send_signal(fd, signal.SIGKILL)
    except (FileNotFoundError, ProcessLookupError, PermissionError):
        pass
    finally:
        os.close(fd)


class Group:
    """What the step started: this process's descendants, and in a scope of its own also the scope's other members."""

    def __init__(self, scope, apart=()):
        """apart: processes of the scope that are not the step's."""
        self.folder = None
        self.apart = {os.getpid(), *apart}
        if scope:
            with open("/proc/self/cgroup", encoding="utf-8") as f:
                path = next((line[3:].strip() for line in f if line.startswith("0::")), "")
            if path.endswith(scope):
                self.folder = f"/sys/fs/cgroup{path}"
        self.cpu0, self.own = self._cpu(), 0
        self.own = self.memory() if self.folder else 0   # this watcher lives in the scope too

    def _read(self, name):
        try:
            with open(f"{self.folder}/{name}", encoding="ascii") as f:
                return dict(line.split()[:2] for line in f if len(line.split()) >= 2)
        except (FileNotFoundError, OSError):
            return {}

    def _cpu(self):
        return int(self._read("cpu.stat").get("usage_usec", 0)) / 1e6 if self.folder else 0.0

    def members(self):
        found = below(os.getpid())
        if self.folder:
            try:
                with open(f"{self.folder}/cgroup.procs", encoding="ascii") as f:
                    pids = {int(x) for x in f.read().split()} - set(found) - self.apart
            except OSError:
                pids = set()
            if pids:
                all_ = processes()
                found.update({p: all_[p][1] for p in pids if p in all_})
        return found

    def memory(self):
        """Bytes in use that are not file cache."""
        if self.folder:
            stat = self._read("memory.stat")
            if "anon" in stat:
                return int(stat["anon"]) + int(stat.get("shmem", 0)) - self.own
        total = 0
        for pid in below(os.getpid()):
            try:
                with open(f"/proc/{pid}/statm", encoding="ascii") as f:
                    v = f.read().split()
                total += (int(v[1]) - int(v[2])) * PAGE
            except (FileNotFoundError, ProcessLookupError):
                pass
        return total

    def killed_for_memory(self):
        """Has the kernel ended something of the step: "own" (over the scope's limit), "machine" (no memory left at all) or ""."""
        said = self._read("memory.events") if self.folder else {}
        return "" if not int(said.get("oom_kill", 0)) else "own" if int(said.get("oom", 0)) else "machine"

    def cpu(self):
        if self.folder:
            return self._cpu() - self.cpu0
        t = os.times()
        return t.children_user + t.children_system


def reap():
    """Collects ended children. {pid: wait status}"""
    out = {}
    while True:
        try:
            pid, status = os.waitpid(-1, os.WNOHANG)
        except ChildProcessError:
            return out
        if pid == 0:
            return out
        out[pid] = status


def clear(group, wait_s=20.0):
    """Ends every member and waits until none is left. Returns those that could not be ended."""
    until = time.monotonic() + wait_s
    while True:
        reap()
        members = group.members()
        if not members or time.monotonic() > until:
            return members
        for pid, started in members.items():
            end(pid, started)
        time.sleep(0.005)


def free(paths):
    out = []
    for p in paths:
        try:
            s = os.statvfs(p)
            out.append(s.f_bavail * s.f_frsize)
        except OSError:
            pass
    return min(out, default=FULL)


def killed_on_the_machine():
    """How often the kernel has ended a process for memory since the machine started."""
    try:
        with open("/proc/vmstat", encoding="ascii") as f:
            return next((int(line.split()[1]) for line in f if line.startswith("oom_kill ")), 0)
    except OSError:
        return 0


def rather(score):
    """How gladly the kernel ends this process, and what it starts from now on, when memory runs out. Returns how it was."""
    with open("/proc/self/oom_score_adj", "r+", encoding="ascii") as f:
        before = int(f.read())
        if score != before:
            f.seek(0)
            f.write(str(score))
    return before


def answer(**fields):
    print(json.dumps({"why": "machinery", "exit": None, **fields}), flush=True)


def main():
    line = sys.stdin.buffer.raw.readline()
    if not line.endswith(b"\n"):
        return  # the engine ended before it had said what to do
    task = json.loads(line)
    subreaper()
    for s in (signal.SIGINT, signal.SIGHUP, signal.SIGTERM):
        signal.signal(s, lambda *_: None)  # not SIG_IGN: the step would inherit that, and could never be interrupted
    if task.get("alive"):  # held as long as anything of the step may live. An engine that takes over the run waits for it
        fcntl.flock(os.open(task["alive"], os.O_RDWR | os.O_CREAT, 0o644), fcntl.LOCK_SH)
    if select.select([0], [], [], 0)[0]:
        answer(why="stopped")
        return
    began, keeper = time.monotonic(), os.getpid()
    group = Group(task["scope"])
    watcher = os.fork()
    if watcher == 0:
        subreaper()  # a child does not inherit it
        watch(task, Group(task["scope"], apart=(keeper,)))
        return
    while True:
        pid, status = os.waitpid(-1, 0)
        if pid == watcher:
            break
    if os.waitstatus_to_exitcode(status) != 0:
        left = len(group.members())
        stuck = clear(group)
        answer(left=left, wall_s=round(time.monotonic() - began, 3), cpu_s=round(group.cpu(), 3),
               note=f"the step's watcher ended without an answer ({_how(status)})" + _stuck(stuck))


def _how(status):
    code = os.waitstatus_to_exitcode(status)
    return f"signal {-code}: somebody killed it" if code < 0 else f"exit {code}"


def _stuck(pids):
    return f"; {len(pids)} processes cannot be ended: {', '.join(map(str, list(pids)[:8]))}" if pids else ""


def watch(task, group):
    ended = []
    signal.signal(signal.SIGTERM, lambda *_: ended.append("told"))
    began, killed = time.monotonic(), killed_on_the_machine()
    out = {"why": "exit", "exit": None, "signal": 0, "left": 0, "note": ""}
    with open(task["log"], "ab") as log:
        mine = rather(task["rather"]) if task.get("rather") else None   # for the step, not for this watcher
        try:
            child = subprocess.Popen(task["argv"], cwd=task["cwd"], env=task["env"], stdin=subprocess.DEVNULL, stdout=log,
                                     stderr=log, start_new_session=True)
        except OSError as e:
            answer(note=f"cannot start {task['argv'][0]}: {e.strerror}. Its first line must be #! and a program that this machine has")
            return
        finally:
            if mine is not None:
                rather(mine)
    gate = select.poll()
    gate.register(0, select.POLLIN | select.POLLHUP)
    main_fd = os.pidfd_open(child.pid)
    gate.register(main_fd, select.POLLIN)
    limit, longest = task["ram_mb"] << 20, 0.1 if group.folder else 0.25  # without a scope a look costs a walk through /proc
    peak, least, status, pause = 0, free(task["disks"]), None, 0.01
    looked, stood = began, 0.0   # what somebody freezes and lets go again has not run in that time, so it counts for no limit
    while status is None and not ended:
        for fd, _ in gate.poll(pause * 1000):
            if fd == 0:
                ended.append("stopped")
        pause = min(pause * 2, longest)
        used = group.memory()
        peak, least = max(peak, used), min(least, free(task["disks"]))
        status = reap().get(child.pid)
        if status is None and used > limit:
            ended.append("memory")
        now = time.monotonic()
        if now - looked > STOOD_S:
            stood += now - looked
        looked = now
        if status is None and now - began - stood > task["limit_s"]:
            ended.append("limit")
    if status is not None:
        ended.clear()  # it had ended by itself before anything here could end it: that is the answer
    out["wall_s"] = round(time.monotonic() - began - stood, 3)
    if not ended:
        out["exit"] = os.WEXITSTATUS(status) if os.WIFEXITED(status) else None
        if os.WIFSIGNALED(status):
            out.update(why="signal", signal=os.WTERMSIG(status))
        until = time.monotonic() + GRACE_S
        while group.members() and time.monotonic() < until:
            time.sleep(0.02)
            reap()
        out["left"] = len(group.members())
    stuck = clear(group)
    by_kernel = group.killed_for_memory()
    if not by_kernel and 9 in (out["signal"], (out["exit"] or 0) - 128) and killed_on_the_machine() > killed:
        by_kernel = "machine"
    if by_kernel == "own":
        ended.insert(0, "memory")
    elif by_kernel and set(ended) == {"told"}:
        ended.clear()   # systemd ends a scope in which the kernel ended a process, if nothing else was agreed: nobody stopped the step
    if ended:
        out.update(why="stopped" if ended[0] == "told" else ended[0], exit=None)
    elif by_kernel:
        out.update(why="machinery", exit=None, note=NO_MEMORY)
    elif out["exit"] != 0 and min(least, free(task["disks"])) < FULL:
        out["why"] = "disk"
    if stuck:
        out.update(why="machinery", exit=None, note="it ended" + _stuck(stuck))
    import resource
    biggest = resource.getrusage(resource.RUSAGE_CHILDREN).ru_maxrss // 1024
    out.update(cpu_s=round(group.cpu(), 3), peak_mb=max(peak >> 20, biggest))
    answer(**out)


if __name__ == "__main__":
    main()

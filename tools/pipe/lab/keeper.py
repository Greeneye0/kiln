# SPDX-License-Identifier: MIT
"""Holds one server: starts it, ends it when told, and leaves nothing behind, whatever happens to the runner.

    python3 -I keeper.py '{"cmd": [...], "cwd": "...", "out": "...", "after": [...] | null, "boss": the runner's process,
                               "limit_s": 1200 | null, "code": a file | null}'

It reads one word a line on stdin (stop, kill) and writes one JSON object a line on stdout: {"pid"} when the server's process is there,
{"ended", "how", "cpu_s", "peak_mb", "left", "stuck"} when nothing of it is left, or when what is left cannot be ended (stuck: its names).
When stdin ends or the runner is no longer this process's parent, the runner is gone: then the server ends too.
limit_s: the longest that this server may live. The runner looks at the clock itself; when it does not (it hangs in a loop, or somebody pressed Ctrl-Z),
the server ends here a little later, and so does the runner, which would keep its place on this machine.
code: gets the server's exit code as a shell tells it, at once when it ends: old drivers wait for that file.
It is a process of its own because a runner that is killed cannot end anything any more. Wine's processes detach themselves from
their parents; this one is made the parent of all of them (a "subreaper"), so none gets away.
"""
import ctypes
import json
import os
import resource
import select
import signal
import subprocess
import sys
import time

GRACE_S = 60.0                  # a stop saves the world first
LATE_S = 30.0                   # so long after limit_s, and once more for the runner to hear of it
STUCK_S = 20.0                  # what a kill has not ended by then waits for a disk or a driver, and nobody can end it
SERVER = "enshrouded_serv"      # the kernel cuts a process name after 15 letters
PR_SET_PDEATHSIG, PR_SET_CHILD_SUBREAPER = 1, 36


def say(**fields):
    try:
        sys.stdout.write(json.dumps(fields) + "\n")
        sys.stdout.flush()
    except (OSError, ValueError):
        pass  # nobody listens any more


def below(root):
    """{pid: name} of every process below root."""
    parent, name = {}, {}
    for d in os.listdir("/proc"):
        if d.isdigit():
            try:
                with open(f"/proc/{d}/stat", "rb") as f:
                    head, _, rest = f.read().rpartition(b")")
                parent[int(d)], name[int(d)] = int(rest.split()[1]), head.split(b"(", 1)[1].decode(errors="replace")
                if rest.split()[0] == b"Z":
                    del name[int(d)]
            except (OSError, ValueError, IndexError):
                pass
    out = {}
    for p in name:
        q, n = p, 0
        while q in parent and q != root and n < 100:
            q, n = parent[q], n + 1
        if q == root and p != root:
            out[p] = name[p]
    return out


def send(pid, sig):
    try:
        os.kill(pid, sig)
    except ProcessLookupError:
        pass


def main(spec):
    prctl = ctypes.CDLL(None, use_errno=True).prctl
    prctl(PR_SET_CHILD_SUBREAPER, 1, 0, 0, 0)
    for s in (signal.SIGINT, signal.SIGHUP):
        signal.signal(s, signal.SIG_IGN)  # a Ctrl-C at the runner's terminal: the runner decides, not we
    asked = []
    signal.signal(signal.SIGTERM, lambda *_: asked.append("kill"))
    me, how, stop_at, kill_at = os.getpid(), "itself", None, None
    over_at = None if spec.get("limit_s") is None else time.monotonic() + spec["limit_s"] + LATE_S

    def child():
        signal.signal(signal.SIGINT, signal.SIG_DFL)
        signal.signal(signal.SIGHUP, signal.SIG_DFL)
        prctl(PR_SET_PDEATHSIG, signal.SIGKILL, 0, 0, 0)
        if os.getppid() != me:
            os._exit(127)

    if spec.get("code") and os.path.exists(spec["code"]):
        os.unlink(spec["code"])
    try:
        with open(spec["out"], "ab") as out:
            server = subprocess.Popen(spec["cmd"], cwd=spec["cwd"], stdin=subprocess.DEVNULL, stdout=out, stderr=out, start_new_session=True, preexec_fn=child)
    except OSError as exc:
        say(ended=None, how="not started", why=str(exc), cpu_s=0, peak_mb=0, left=0, stuck=[])
        return
    say(pid=server.pid)

    def names(want=SERVER):
        return [p for p, n in below(me).items() if n == want] or ([server.pid] if server.poll() is None else [])

    rest, closed = b"", False
    while server.poll() is None:
        if select.select([] if closed else [0], [], [], 0.1)[0]:
            data = os.read(0, 4096)
            closed = not data
            *words, rest = (rest + data).split(b"\n")
            asked += [w.decode(errors="replace").strip() for w in words] + (["kill"] if closed else [])
        elif closed:
            time.sleep(0.1)
        late = over_at is not None and time.monotonic() > over_at
        if kill_at is None and (late or os.getppid() != spec["boss"]):  # the parent: a second way to see it, should the first one ever fail
            asked.append("kill")
        while asked:
            word = asked.pop(0)
            if word == "stop" and stop_at is None:
                stop_at, how = time.monotonic(), "stop"
                for p in names():
                    send(p, signal.SIGINT)
            elif word == "kill":
                how, kill_at = "kill", kill_at or time.monotonic()
                for p in names():
                    send(p, signal.SIGKILL)
        if how == "stop" and time.monotonic() - stop_at > spec.get("grace_s", GRACE_S):
            how, kill_at = "forced", time.monotonic()
            for p in names():
                send(p, signal.SIGKILL)
        if kill_at and time.monotonic() - kill_at > STUCK_S:
            break
    if spec.get("code") and server.returncode is not None:
        try:
            os.makedirs(os.path.dirname(spec["code"]), exist_ok=True)
            with open(spec["code"] + ".new", "w", encoding="ascii") as f:
                f.write(f"{server.returncode if server.returncode >= 0 else 128 - server.returncode}\n")
            os.replace(spec["code"] + ".new", spec["code"])  # whoever waits for the file never reads half of it
        except OSError:
            pass  # nobody waits for it then
    if spec.get("after"):  # wineserver -k: Wine's own way to end what the server left running
        try:
            subprocess.run(spec["after"], cwd=spec["cwd"], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=15)
        except (OSError, subprocess.TimeoutExpired):
            pass
    end, left = time.monotonic() + 3, set()
    while (now := below(me)) and time.monotonic() < end + STUCK_S:
        if time.monotonic() > end:  # what does not go by itself
            left |= set(now)
            for p in now:
                send(p, signal.SIGKILL)
        time.sleep(0.05)
        reap()
    reap()
    use = resource.getrusage(resource.RUSAGE_CHILDREN)
    say(ended=server.returncode, how=how, cpu_s=round(use.ru_utime + use.ru_stime, 2), peak_mb=use.ru_maxrss // 1024, left=len(left), stuck=sorted(now.values()))
    if over_at is not None and time.monotonic() > over_at and not closed and not select.select([0], [], [], LATE_S)[0] and os.getppid() == spec["boss"]:
        send(spec["boss"], signal.SIGKILL)  # one that hears closes our stdin


def reap():
    try:
        while os.waitpid(-1, os.WNOHANG)[0]:
            pass
    except ChildProcessError:
        pass


if __name__ == "__main__":
    main(json.loads(sys.argv[1]))

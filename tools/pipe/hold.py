# SPDX-License-Identifier: MIT
"""`pipe unit` (the door says `pipe hold --post`): starts a run that outlives the connection it was started over, and waits for its end.

The engine gets a checkout of its own beside the runs and a systemd unit of its own. If the connection ends, only this program
ends; the engine goes on. Started again with the same post box, it finds the engine and waits again.
"""
import os
import shlex
import shutil
import subprocess
import sys
import tempfile
import time

import execute
import keys
import post as posts
import runs
import slices
from formats import PipeError, infra

OURS = (b"tools/pipe/", b"tools/release/lib/", b"pipeline/image/")
STARTS = 3       # an engine that dies without an answer is started again, it goes on where it was
UP_S = float(os.environ.get("PIPE_UP_S", 60))
GONE_S = 75      # so long systemd may take to end a unit of the same name: its TimeoutStopSec, and a little
LONGEST_S = int(os.environ.get("PIPE_UNIT_MAX_S", 8 * 3600))   # so long the unit lives at most, whoever forgets it


def checkout(repo, commit, folder):
    """The folder the connection's job works in belongs to that job, so the engine gets a checkout of its own. Only the engine's own
    files are written out: it takes every other file from git, and git is told that they are left out on purpose."""
    def git(where, *args, data=None):
        r = subprocess.run(["git", "-C", where, *args], input=data, capture_output=True)
        if r.returncode:
            raise infra(f"no checkout of {commit[:12]} in {folder}: {r.stderr.decode(errors='replace').strip()[-300:]}")
        return r.stdout
    if os.path.exists(f"{folder}.whole"):
        have = git(folder, "rev-parse", "HEAD").decode().strip()
        if have != commit:
            raise PipeError(f"{folder} holds the commit {have[:12]}, not {commit[:12]}: this unit name belongs to another run")
        return
    execute.make_away(folder)
    os.makedirs(os.path.dirname(folder), exist_ok=True)
    git(repo, "worktree", "prune")
    git(repo, "worktree", "add", "--detach", "--force", "--no-checkout", folder, commit)
    git(folder, "read-tree", "HEAD")
    names = git(folder, "ls-files", "-z").split(b"\0")[:-1]
    ours = [n for n in names if n.startswith(OURS)]
    git(folder, "update-index", "-z", "--skip-worktree", "--stdin", data=b"\0".join(n for n in names if not n.startswith(OURS)) + b"\0")
    git(folder, "checkout-index", "-f", "-z", "--stdin", data=b"\0".join(ours) + b"\0")
    with open(f"{folder}.whole", "w", encoding="ascii"):
        pass


def start(unit, folder, argv, log, up=lambda: False):
    """Detached: a unit of this user's systemd, which stays when nobody is logged in; on a machine whose jobs have a limit together a unit of
    the system, below that limit (slices.py). PIPE_DETACH=process: a plain process. up() says whether the engine is there."""
    env = {k: v for k, v in os.environ.items() if k in ("PATH", "HOME", "LANG", "USER", *execute.LAB_ENV) or k.startswith("PIPE_") and k != "PIPE_MARK"}
    command = [sys.executable, f"{folder}/tools/pipe/pipe", *argv]
    if os.environ.get("PIPE_DETACH") == "process":
        with open(log, "ab") as f:
            subprocess.Popen(command, cwd=folder, env=env, stdin=subprocess.DEVNULL, stdout=f, stderr=f, start_new_session=True)
        return
    limits = ["-p", "KillMode=mixed", "-p", "TimeoutStopSec=60", "-p", f"RuntimeMaxSec={LONGEST_S}", "-p", f"StandardOutput=append:{log}", "-p",
              f"StandardError=append:{log}"]
    if slices.limited():
        return _start_below(unit, folder, [*limits, *(f"--setenv={k}={v}" for k, v in env.items()), "--", *command], log, up)
    user = env["USER"] if "USER" in env else str(os.getuid())
    subprocess.run(["sudo", "-n", "loginctl", "enable-linger", user], stdin=subprocess.DEVNULL, capture_output=True)
    here = {**os.environ, "XDG_RUNTIME_DIR": os.environ.get("XDG_RUNTIME_DIR") or f"/run/user/{os.getuid()}"}
    for _ in range(50):   # the user's systemd comes up with the first login or with lingering
        if os.path.exists(f"{here['XDG_RUNTIME_DIR']}/bus"):
            break
        time.sleep(0.1)
    words = ["systemd-run", "--user", "--quiet", "--collect", f"--unit={unit}", f"--working-directory={folder}", *limits]
    _systemd_run([*words, *(f"--setenv={k}={v}" for k, v in env.items()), "--", *command], here)


def _systemd_run(words, env=None):
    r = subprocess.run(words, env=env, stdin=subprocess.DEVNULL, capture_output=True, text=True)
    if r.returncode:
        raise infra(f"systemd did not start the run as a unit of its own, and it must outlive this connection: {r.stderr.strip()[-300:]}")


def _start_below(unit, folder, rest, log, up):
    """A unit of the system with this user's uid, in a slice of its own below the limit of all jobs. Whatever ends the unit, systemd then
    starts slices.py, which ends the slice. Nobody ends the unit by its own name (RefuseManualStop): on a rented machine the daily update of
    Ubuntu restarts every service that has an old library open (needrestart), and the engine was one of them on 12-25."""
    of, until = slices.name_of(unit), time.monotonic() + GONE_S
    while slices.show(unit, "ActiveState") not in ("inactive", "failed", ""):
        if up():
            return   # somebody else started it a moment ago
        if time.monotonic() > until:
            raise infra(f"{unit} has no engine, and systemd has not ended it after {GONE_S} s")
        time.sleep(0.2)
    if slices.show(of, "ActiveState") not in ("inactive", ""):
        slices.end(of)
    with open(log, "ab"):   # systemd would make it, as root
        pass
    after = shlex.join([sys.executable, "-I", "-S", f"{folder}/tools/pipe/slices.py", of, f"{unit}.service"])
    _systemd_run(["sudo", "-n", "systemd-run", "--quiet", "--collect", f"--unit={unit}", f"--slice={of}", f"--uid={os.getuid()}", f"--gid={os.getgid()}",
                  f"--working-directory={folder}", "-p", "OOMPolicy=continue", "-p", "RefuseManualStop=yes", "-p", f"ExecStopPost={after}", *rest])


def hold(folder, unit, argv, repo, commit, say=print):
    """Until the engine has given an answer. Its answer is in the run; this returns 0 when there is one."""
    post = posts.Post(folder)
    place = os.path.abspath(os.path.expanduser(os.environ.get("PIPE_RUNS") or "~/kiln-runs"))
    trees = f"{place}/.trees/{unit}"
    for n in range(STARTS + 1):
        if not post.held() and post.end() is None:
            if n == STARTS:
                break
            checkout(repo, commit, trees)
            say(f"starts {unit}" + (" again: its engine ended without an answer" if n else ""))
            start(unit, trees, argv, f"{post.folder}/engine.log", post.held)
            until = time.monotonic() + UP_S
            while not post.held() and post.end() is None and time.monotonic() < until:
                time.sleep(0.05)
        while post.held():
            time.sleep(0.5)
        if post.end() is not None:
            say(f"{unit} has ended")
            return 0
    try:
        with open(f"{post.folder}/engine.log", encoding="utf-8", errors="replace") as f:
            last = f.read()[-1500:]
    except FileNotFoundError:
        last = ""
    raise infra(f"the engine of {unit} was started {STARTS} times and ended without an answer each time. Its last words:\n{last}")


def tidy(repo, days=runs.KEEP_DAYS):
    """What killed helpers left at once, and after a time the post boxes and checkouts of ended runs and what killed engines left."""
    slices.sweep()
    place = os.path.abspath(os.path.expanduser(os.environ.get("PIPE_RUNS") or "~/kiln-runs"))
    entries = lambda folder: list(os.scandir(folder)) if os.path.isdir(folder) else []
    for e in entries(f"{place}/.post"):
        work = work_folder(place, e.path)
        if os.path.lexists(work) and not posts.Post(e.path).held():   # a helper holds its box before it makes its folder
            try:
                execute.make_away(work)
            except PipeError:
                pass   # a step of it is just ending: another day
    old = [e.path for kind in (".post", ".trees") for e in entries(f"{place}/{kind}")
           if _old(e, days) and not (kind == ".post" and posts.Post(e.path).held())]
    old += [e.path for e in entries(place) if e.name.startswith(".work-") and _old(e, days)]   # of a box that lay somewhere else
    for path in old:
        execute.make_away(path)
    if old:
        subprocess.run(["git", "-C", repo, "worktree", "prune"], capture_output=True)
    for e in entries(tempfile.gettempdir()):
        if e.name.startswith("pipe-tree-") and _old(e, days):
            shutil.rmtree(e.path, ignore_errors=True)


def _old(entry, days):
    try:
        s = entry.stat(follow_symlinks=False)
    except FileNotFoundError:
        return False   # somebody else tidies too
    return s.st_uid == os.getuid() and time.time() - s.st_mtime > days * 86400


def work_folder(place, post):
    """Where the helper with this post box works. It is there only while the helper is."""
    return f"{place}/.work-{keys.key_of(os.path.abspath(post).encode())[:12]}"

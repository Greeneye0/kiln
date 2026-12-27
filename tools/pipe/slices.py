# SPDX-License-Identifier: MIT
"""One slice for everything of a run, on a machine whose jobs have a memory limit together.

There the system's slice PIPE_SLICE (kiln-jobs.slice) has a MemoryMax, so that the machine stays reachable however full it is. What a
user's own systemd starts is not in it, and neither are Docker's containers by themselves. So `pipe hold` starts the engine there as a
unit of the system, with this user's uid, in a slice of the run's own below it; the scopes of the steps and the containers of the sealed
ones lie in the same slice. When the unit ends, however that happens, systemd starts this file, and that ends the slice.

It needs `sudo -n`. Where the slice has no limit, or without sudo, nothing here is used. PIPE_SLICE= (empty) switches it off.

    slices.py SLICE UNIT      what systemd runs after the engine's unit: ends everything in the slice but that unit itself"""
import functools
import os
import re
import subprocess
import sys
import time

KILL_S = 45        # so long may it take to end a slice; the unit's TimeoutStopSec is longer
YOUNG_S = 60       # a slice without a unit is left alone for so long: its unit may just be coming
RATHER = 200       # the kernel's oom_score_adj for a step: when all jobs together have no memory left, it goes before its engine
# Root's shell; $0 = the slice, $1 = the unit in it that runs this, or nothing. Looks until twice in a row nothing is there: a container that
# Docker was just making comes a moment later. A container is removed too, not only ended.
END = r"""
at=$(systemctl show -P ControlGroup "$0")
case "$at" in */"$0") ;; *) at= ;; esac
end=$(($(date +%s) + KILL_S)) calm=0
while [ $calm -lt 2 ] && [ "$(date +%s)" -lt $end ]; do
  left=
  if [ -n "$at" ]; then
    for g in /sys/fs/cgroup"$at"/*/; do
      g=${g%/}
      if [ "${g##*/}" != "$1" ] && grep -qs 'populated 1' "$g/cgroup.events"; then
        left=1; echo "${g##*/}"; echo 1 >"$g/cgroup.kill"
      fi
    done
  fi
  if [ -e /run/docker.pid ]; then
    for c in $(timeout 20 docker ps --all --quiet | xargs -r timeout 20 docker inspect --format '{{.HostConfig.CgroupParent}}={{.Name}}' 2>/dev/null); do
      [ "${c%%=*}" = "$0" ] || continue
      left=1; echo "container ${c#*=/}"; timeout 20 docker rm --force --volumes "${c#*=/}" >/dev/null 2>&1
    done
  fi
  if [ -n "$left" ]; then calm=0; else calm=$((calm + 1)); fi
  sleep 0.2
done
systemctl stop ${1:+--no-block} "$0"
""".replace("KILL_S", str(KILL_S))


def step_score():
    """The engine itself can have inherited a higher OOM score from a job or an outer step."""
    with open("/proc/self/oom_score_adj", encoding="ascii") as f:
        return min(1000, max(0, int(f.read())) + RATHER)


def parent():
    return os.environ.get("PIPE_SLICE", "kiln-jobs.slice")


def name_of(unit):
    """The slice of the run with this unit. Its own part has no dash: a dash nests."""
    return f"{parent().removesuffix('.slice')}-pipe_{re.sub('[^A-Za-z0-9]', '_', unit.removeprefix('kiln-pipe-'))}.slice"


def _run(*words, timeout=30):
    """(exit code, output, errors); (None, "", why) if it does not start or does not end."""
    try:
        r = subprocess.run(words, stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=timeout)
        return r.returncode, r.stdout, r.stderr.strip()
    except (OSError, subprocess.TimeoutExpired) as e:
        return None, "", str(e)


def show(unit, field):
    return _run("systemctl", "show", "-P", field, unit)[1].strip()


@functools.lru_cache(1)
def sudo():
    return _run("sudo", "-n", "true")[0] == 0


def limited():
    """Do the jobs of this machine have a memory limit together, and may this user start something below it?"""
    return bool(parent()) and os.path.exists("/sys/fs/cgroup/cgroup.controllers") and show(parent(), "MemoryMax").isdigit() and sudo()


def group(pid="self"):
    """The path of a process's control group."""
    try:
        with open(f"/proc/{pid}/cgroup", encoding="utf-8") as f:
            return next((line[3:].strip() for line in f if line.startswith("0::")), "")
    except OSError:
        return ""


def inside():
    """The slice that this process is in, if it is one below PIPE_SLICE: the run's, or that of the job that pipe was started in. Else ""."""
    slices = [x for x in group().split("/") if x.endswith(".slice")]
    return slices[-1] if parent() in slices[:-1] else ""


def take(pid, scope, ram_mb, weight=0):
    """Puts a process, which does nothing yet, into a scope of its own in this slice. Returns "" or what went wrong. The process stays
    this one's child with this user's uid: only systemd's part of it needs root. weight: its CPUWeight, 0 = systemd's own."""
    props = [("PIDs", "au", "1", str(pid)), ("Slice", "s", inside()), ("MemoryMax", "t", str(ram_mb << 20)), ("MemorySwapMax", "t", "0"),
             ("CollectMode", "s", "inactive-or-failed"), ("TimeoutStopUSec", "t", "2000000"),
             *([("CPUWeight", "t", str(weight))] if weight else []),
             ("OOMPolicy", "s", "continue")]   # the kernel ends one process for memory. What that means for the step, its watcher says
    code, _, errors = _run("sudo", "-n", "busctl", "call", "org.freedesktop.systemd1", "/org/freedesktop/systemd1", "org.freedesktop.systemd1.Manager",
                           "StartTransientUnit", "ssa(sv)a(sa(sv))", scope, "fail", str(len(props)), *(w for p in props for w in p), "0")
    if code != 0:
        return errors or f"busctl ended with {code}"
    until = time.monotonic() + 10
    while not group(pid).endswith(f"/{scope}"):   # systemd answers before it has moved it
        if time.monotonic() > until:
            return "the process is not in it after 10 s"
        time.sleep(0.005)
    return ""


def end(of, spare=""):
    """Ends everything in a slice, its containers too, and the slice. spare: the unit that this runs in. Returns the names of what was left."""
    return sorted(set(_run("sudo", "-n", "sh", "-c", END, of, spare, timeout=KILL_S + 10)[1].splitlines()))


def sweep():
    """Ends the slices of runs whose unit is no more: what should have ended them was killed too."""
    if not limited():
        return
    listed = _run("systemctl", "list-units", "--plain", "--no-legend", "--type=slice", f"{parent().removesuffix('.slice')}-pipe_*")[1]
    for of in (line.split()[0] for line in listed.splitlines() if line.strip()):
        at, since = show(of, "ControlGroup"), show(of, "ActiveEnterTimestampMonotonic")
        try:
            works = any(n.endswith(".service") for n in os.listdir(f"/sys/fs/cgroup{at}")) if at else True
        except FileNotFoundError:
            continue
        if not works and since.isdigit() and time.monotonic() - int(since) / 1e6 > YOUNG_S:
            end(of)


if __name__ == "__main__":
    left = end(*sys.argv[1:3])
    if left:
        print(f"pipe: ended what the engine had left: {', '.join(left[:20])}", flush=True)

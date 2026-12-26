# SPDX-License-Identifier: MIT
"""keeper.py for Windows, where the server runs without Wine: the same call, the same words on stdin, the same lines on stdout.

The server and everything it starts are in a job object that only this process has open. Windows ends all that is in it when this process is gone, however
that came, and this process ends when its stdin does: so nothing outlives the runner."""
import ctypes
import json
import os
import queue
import subprocess
import sys
import threading
import time

GRACE_S = 60.0                  # a stop saves the world first
LATE_S = 30.0
STUCK_S = 20.0
NEW_GROUP, NO_WINDOW, SUSPENDED = 0x200, 0x08000000, 0x4
# Ctrl-Break to the server's own console, by a process that may let its own go. The game takes it as Ctrl-C: it saves and ends
BREAK = ("import ctypes, sys, time; k = ctypes.windll.kernel32; k.FreeConsole(); p = int(sys.argv[1]); "
         "ok = k.AttachConsole(p) and k.GenerateConsoleCtrlEvent(1, p); time.sleep(0.2); sys.exit(not ok)")


def say(**fields):
    try:
        sys.stdout.write(json.dumps(fields) + "\n")
        sys.stdout.flush()
    except (OSError, ValueError):
        pass  # nobody listens any more


class Job:
    """The server in its job object."""

    def __init__(self, spec):
        k, n = ctypes.WinDLL("kernel32", use_last_error=True), ctypes.WinDLL("ntdll")
        k.CreateJobObjectW.restype = ctypes.c_void_p
        self.k, self.job = k, ctypes.c_void_p(k.CreateJobObjectW(None, None))
        self.limits = self._limits()
        self.limits.flags = 0x2000  # KILL_ON_JOB_CLOSE
        if not self.job or not k.SetInformationJobObject(self.job, 9, ctypes.byref(self.limits), ctypes.sizeof(self.limits)):
            raise ctypes.WinError(ctypes.get_last_error())
        with open(spec["out"], "ab") as out:
            self.p = subprocess.Popen(spec["cmd"], cwd=spec["cwd"], stdin=subprocess.DEVNULL, stdout=out, stderr=out, creationflags=NEW_GROUP | NO_WINDOW | SUSPENDED)
        handle = ctypes.c_void_p(int(self.p._handle))
        if not k.AssignProcessToJobObject(self.job, handle) or n.NtResumeProcess(handle):
            why = ctypes.WinError(ctypes.get_last_error())
            self.p.kill()
            raise why
        self.pid = self.p.pid

    @staticmethod
    def _limits():
        class Limits(ctypes.Structure):  # JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            _fields_ = [("times", ctypes.c_longlong * 2), ("flags", ctypes.c_uint32), ("min_set", ctypes.c_size_t), ("max_set", ctypes.c_size_t), ("processes", ctypes.c_uint32),
                        ("affinity", ctypes.c_size_t), ("priority", ctypes.c_uint32), ("scheduling", ctypes.c_uint32), ("io", ctypes.c_ulonglong * 6),
                        ("process_memory", ctypes.c_size_t), ("job_memory", ctypes.c_size_t), ("peak_process", ctypes.c_size_t), ("peak_job", ctypes.c_size_t)]
        return Limits()

    def _ask(self, which, into):
        self.k.QueryInformationJobObject(self.job, which, ctypes.byref(into), ctypes.sizeof(into), None)
        return into

    def code(self):
        """The server's exit code, or None while it runs."""
        return self.p.poll()

    def stop(self):
        subprocess.Popen([sys.executable, "-I", "-c", BREAK, str(self.pid)], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, creationflags=NO_WINDOW)

    def kill(self):
        self.k.TerminateJobObject(self.job, 1)

    def _count(self):
        class Count(ctypes.Structure):  # JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
            _fields_ = [("user", ctypes.c_longlong), ("kernel", ctypes.c_longlong), ("now", ctypes.c_longlong * 2), ("faults", ctypes.c_uint32), ("all", ctypes.c_uint32),
                        ("active", ctypes.c_uint32), ("ended", ctypes.c_uint32)]
        return self._ask(1, Count())

    def alive(self):
        """How many processes of it live."""
        return self._count().active

    def use(self):
        """(seconds of CPU, the most memory in MB)."""
        c = self._count()
        return (c.user + c.kernel) / 1e7, self._ask(9, self.limits).peak_job >> 20


def listen(words):
    """Every line of stdin as a word, and its end as a last "kill"."""
    rest = b""
    while data := os.read(0, 4096):
        *lines, rest = (rest + data).split(b"\n")
        for line in lines:
            words.put(line.decode(errors="replace").strip())
    words.put("kill")


def main(spec, begin=Job):
    try:
        server = begin(spec)
    except OSError as exc:
        return say(ended=None, how="not started", why=str(exc), cpu_s=0, peak_mb=0, left=0, stuck=[])
    say(pid=server.pid)
    words, how, stop_at, kill_at = queue.SimpleQueue(), "itself", None, None
    over_at = None if spec.get("limit_s") is None else time.monotonic() + spec["limit_s"] + LATE_S
    threading.Thread(target=listen, args=(words,), daemon=True).start()
    while server.code() is None:
        try:
            word = words.get(timeout=0.1)
        except queue.Empty:
            word = ""
        now = time.monotonic()
        if word == "stop" and stop_at is None:
            stop_at, how = now, "stop"
            server.stop()
        elif how == "stop" and now - stop_at > spec.get("grace_s", GRACE_S):
            how, word = "forced", "kill"
        elif kill_at is None and over_at is not None and now > over_at:
            word = "kill"
        if word == "kill":
            how, kill_at = "forced" if how == "forced" else "kill", kill_at or now
            server.kill()
        if kill_at and now - kill_at > STUCK_S:
            break
    end = time.monotonic() + 3
    while server.alive() and time.monotonic() < end:
        time.sleep(0.05)
    if left := server.alive():  # what does not go by itself
        server.kill()
        end = time.monotonic() + STUCK_S
        while server.alive() and time.monotonic() < end:
            time.sleep(0.05)
    cpu_s, peak_mb = server.use()
    say(ended=server.code(), how=how, cpu_s=round(cpu_s, 2), peak_mb=peak_mb, left=left, stuck=["the server"] * bool(server.alive()))


if __name__ == "__main__":
    main(json.loads(sys.argv[1]))

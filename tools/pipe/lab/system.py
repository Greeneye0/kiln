# SPDX-License-Identifier: MIT
"""What Linux and Windows do differently for a lab. On Windows the dedicated server runs as it is, without Wine: there is no `wine` and no `prefix` part, and
keeper_win.py holds the server. `try`, `ask` and `drive` are for Linux.

Whoever has a Windows machine: Windows 10 1809 or later (the way a read-only file is deleted here) and Python 3.12 or later."""
import contextlib
import getpass
import os
from pathlib import Path
import queue
import re
import select
import shutil
import tempfile
import threading

WINDOWS = os.name == "nt"
if WINDOWS:
    import ctypes
    from ctypes import wintypes
    import msvcrt
else:
    import fcntl
    import pwd

HIDDEN = 0x08000000 | 0x00000200  # CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP


def _call(name, *args, result=None):
    """A function of kernel32 that says 0 when it fails; that is raised as the OSError it is."""
    f = getattr(ctypes.WinDLL("kernel32", use_last_error=True), name)
    f.restype = result or wintypes.BOOL
    if not (got := f(*args)):
        raise ctypes.WinError(ctypes.get_last_error())
    return got


# ---- who, and how much of it ------------------------------------------------------------------------------------------------------

def home():
    """The user's own folder. A step of the engine has no HOME of the machine's."""
    return str(Path.home()) if WINDOWS else pwd.getpwuid(os.getuid()).pw_dir


def shared_folder(name):
    """A folder of this user that every runner on this machine finds, whatever folders it was given."""
    return Path(tempfile.gettempdir()) / f"{name}-{re.sub(r'[^A-Za-z0-9]', '_', getpass.getuser())}" if WINDOWS else Path(f"/tmp/{name}-{os.getuid()}")


def cores():
    return os.cpu_count() or 1 if WINDOWS else len(os.sched_getaffinity(0))


def load():
    """The machine's load in the last minute, or None: Windows counts none."""
    return None if WINDOWS else round(os.getloadavg()[0], 1)


def machine():
    return os.environ.get("COMPUTERNAME", "windows") if WINDOWS else os.uname().nodename


def memory():
    """(total, available) in GB."""
    if WINDOWS:
        class Status(ctypes.Structure):
            _fields_ = [("size", wintypes.DWORD), ("load", wintypes.DWORD), *((n, ctypes.c_ulonglong) for n in ("total", "free", "page", "page_free", "virtual", "virtual_free", "more"))]
        got = Status(size=ctypes.sizeof(Status))
        _call("GlobalMemoryStatusEx", ctypes.byref(got))
        return got.total / 1e9, got.free / 1e9
    got = dict(re.findall(r"^(\w+):\s+(\d+) kB", Path("/proc/meminfo").read_text(), re.M))
    return int(got["MemTotal"]) / 1e6, int(got["MemAvailable"]) / 1e6


def foreign(mine, most=5):
    """The largest processes of this machine that are not ours: [{name, mb}]. On Windows nobody asks: that needs a program of its own."""
    if WINDOWS:
        return []
    out, page = [], os.sysconf("SC_PAGE_SIZE")
    for d in os.listdir("/proc"):
        if d.isdigit() and int(d) not in mine:
            try:
                rss = int(Path(f"/proc/{d}/statm").read_text().split()[1]) * page
                out.append((rss, Path(f"/proc/{d}/comm").read_text().strip()))
            except (OSError, IndexError):
                pass
    return [dict(name=n, mb=round(r / 1e6)) for r, n in sorted(out, reverse=True)[:most]]


# ---- locks ------------------------------------------------------------------------------------------------------------------------

def lock(file, shared=False, wait=False):
    """Locks an open file until it is closed or its process is gone. False when somebody else has it and wait is not set."""
    if not WINDOWS:
        try:
            fcntl.flock(file, (fcntl.LOCK_SH if shared else fcntl.LOCK_EX) | (0 if wait else fcntl.LOCK_NB))
            return True
        except BlockingIOError:
            return False

    class Overlapped(ctypes.Structure):
        _fields_ = [("a", ctypes.c_void_p), ("b", ctypes.c_void_p), ("offset", wintypes.DWORD), ("high", wintypes.DWORD), ("event", wintypes.HANDLE)]
    at = Overlapped(offset=0, high=1)  # a byte far behind the end: a lock of Windows also keeps others from reading what it covers
    try:
        _call("LockFileEx", wintypes.HANDLE(msvcrt.get_osfhandle(file.fileno())), (0 if shared else 2) | (0 if wait else 1), 0, 1, 0, ctypes.byref(at))
        return True
    except OSError as exc:
        if exc.winerror == 33:  # ERROR_LOCK_VIOLATION
            return False
        raise


# ---- files that are links to a part's ------------------------------------------------------------------------------------------------

def unlink(path):
    """Takes one name of a file away. A part's file is read-only, and on Windows all names of a file share that: it must stay so for the others."""
    if not WINDOWS:
        return Path(path).unlink(missing_ok=True)
    try:  # DELETE, shared with everybody, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS
        create = ctypes.WinDLL("kernel32", use_last_error=True).CreateFileW
        create.restype = wintypes.HANDLE
        h = create(str(path), 0x00010000, 7, None, 3, 0x02200000, None)
        if h == wintypes.HANDLE(-1).value:
            raise ctypes.WinError(ctypes.get_last_error())
        try:
            how = wintypes.DWORD(0x1 | 0x2 | 0x10)  # DELETE | POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE
            _call("SetFileInformationByHandle", wintypes.HANDLE(h), 21, ctypes.byref(how), ctypes.sizeof(how))  # FileDispositionInfoEx
        finally:
            _call("CloseHandle", wintypes.HANDLE(h))
    except FileNotFoundError:
        pass


def remove(folder):
    """A folder with read-only files in it, some of them links to files that stay."""
    def again(f, path, exc):
        with contextlib.suppress(OSError):
            if WINDOWS and os.path.isfile(path):
                return unlink(path)
            os.chmod(os.path.dirname(path), 0o755)
            f(path)
    shutil.rmtree(folder, onexc=again)


# ---- what a program says ----------------------------------------------------------------------------------------------------------

class Pipe:
    """The output of a program: read(seconds) gives what came, b"" at its end, None when nothing came for so long."""

    def __init__(self, stream):
        self.stream = stream
        if WINDOWS:  # select knows only sockets there
            self.came = queue.SimpleQueue()
            threading.Thread(target=self._pump, daemon=True).start()

    def _pump(self):
        data = b"-"
        while data:
            try:
                data = os.read(self.stream.fileno(), 1 << 16)
            except (OSError, ValueError):
                data = b""
            self.came.put(data)

    def read(self, seconds):
        if WINDOWS:
            try:
                return self.came.get(timeout=max(seconds, 0.001))
            except queue.Empty:
                return None
        return os.read(self.stream.fileno(), 1 << 16) if select.select([self.stream], [], [], max(0, seconds))[0] else None

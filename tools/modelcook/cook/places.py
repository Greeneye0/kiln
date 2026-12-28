# SPDX-License-Identifier: MIT
"""Shared places for every cook running on this machine (modelcook, animcook, kiln-manage::cook_pool).

Places are kernel-locked files (`slot0`, `slot1`, ...) in one temp directory per user (`kiln-cook-slots<uid>`, or
`KILN_COOK_PLACES` in tests). Because every lock is owned by an open file descriptor, a process that crashes or is
killed gives all of its places back at once.

Beside the places:
- `play` (shared lock): held while the player waits at Play. Every cook checks it between two pieces and opens up to
  `threads - 1` places at normal priority.
- `peer0`, `peer1`, ... (exclusive lock): one per active cook/farm sharing places, so each computes a fair share
  `max(1, cap // peers)` without collapsing when two cooks both want all cores.
- `wait` (shared lock): held by a cook/farm that has fewer places than its fair share (and wants more). A peer holding
  more than its fair share sees `wait` between two pieces and gives one place back, letting a second cook climb to its
  share instead of running a whole step alone.

Background rules:
- Normal background: half the machine's threads (`max(1, threads // 2)`), lowered priority.
- Another game runs (machine more than half busy without background cooks, checked between pieces): at most two places.
- Play waiting (`play` locked): all threads but one (`max(1, threads - 1)`), normal priority.
"""
import ctypes
import errno
import os
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path, PurePosixPath

ENV_DIR = "KILN_COOK_PLACES"
ENV_PLAY = "KILN_COOK_PLAY"

PER_HELPER = 700 << 20
RESERVE = 1536 << 20
OTHER_GAME_MAX = 2
BUSY_LIMIT = 0.5
SAMPLE_EVERY = 0.5
PLAY_CHECK_EVERY = 0.2
YIELD_GAP = 0.05
MAX_PEERS = 64

# ---------------------------------------------------------------------------------------------------- locking ----

_LOCK_OK = 1
_LOCK_BUSY = 0
_LOCK_UNSUPPORTED = -1

if os.name == "nt":
    import msvcrt

    _LOCKFILE_FAIL_IMMEDIATELY = 0x00000001
    _LOCKFILE_EXCLUSIVE_LOCK = 0x00000002
    _NORMAL_PRIORITY_CLASS = 0x00000020
    _BELOW_NORMAL_PRIORITY_CLASS = 0x00004000
    _WIN_ERROR_SHARING_VIOLATION = 32
    _WIN_ERROR_LOCK_VIOLATION = 33
    _K32 = ctypes.WinDLL("kernel32", use_last_error=True)

    class _Overlapped(ctypes.Structure):
        _fields_ = [
            ("Internal", ctypes.c_void_p),
            ("InternalHigh", ctypes.c_void_p),
            ("Offset", ctypes.c_uint32),
            ("OffsetHigh", ctypes.c_uint32),
            ("hEvent", ctypes.c_void_p),
        ]

    _K32.LockFileEx.argtypes = [ctypes.c_void_p, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_uint32, ctypes.POINTER(_Overlapped)]
    _K32.LockFileEx.restype = ctypes.c_int
    _K32.UnlockFileEx.argtypes = [ctypes.c_void_p, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_uint32, ctypes.POINTER(_Overlapped)]
    _K32.UnlockFileEx.restype = ctypes.c_int

    def _win_lock_state(fd, flags):
        try:
            handle = msvcrt.get_osfhandle(fd)
            ov = _Overlapped()
            ctypes.set_last_error(0)
            if _K32.LockFileEx(ctypes.c_void_p(handle), flags, 0, 1, 0, ctypes.byref(ov)):
                return _LOCK_OK
            err = ctypes.get_last_error()
            if err in (_WIN_ERROR_LOCK_VIOLATION, _WIN_ERROR_SHARING_VIOLATION):
                return _LOCK_BUSY
            return _LOCK_UNSUPPORTED
        except (OSError, AttributeError):
            return _LOCK_UNSUPPORTED

    def _win_unlock(fd):
        try:
            handle = msvcrt.get_osfhandle(fd)
            ov = _Overlapped()
            _K32.UnlockFileEx(ctypes.c_void_p(handle), 0, 1, 0, ctypes.byref(ov))
        except (OSError, AttributeError):
            pass

    def _lock_ex_state(fd):
        return _win_lock_state(fd, _LOCKFILE_EXCLUSIVE_LOCK | _LOCKFILE_FAIL_IMMEDIATELY)

    def _lock_sh_state(fd):
        return _win_lock_state(fd, _LOCKFILE_FAIL_IMMEDIATELY)

    def lock_ex(fd):
        """Exclusive non-blocking lock on byte 0 (matches Rust File::try_lock)."""
        return _lock_ex_state(fd) == _LOCK_OK

    def lock_sh(fd):
        """Shared non-blocking lock on byte 0 (matches Rust File::try_lock_shared)."""
        return _lock_sh_state(fd) == _LOCK_OK

    def unlock(fd):
        _win_unlock(fd)

    def set_priority(proc, play):
        """Updates a running Windows child process's priority class (normal for Play, below normal otherwise)."""
        try:
            handle = getattr(proc, "_handle", None)
            if handle:
                k32 = ctypes.windll.kernel32
                k32.SetPriorityClass.argtypes = [ctypes.c_void_p, ctypes.c_uint32]
                k32.SetPriorityClass.restype = ctypes.c_int
                k32.SetPriorityClass(ctypes.c_void_p(int(handle)), _NORMAL_PRIORITY_CLASS if play else _BELOW_NORMAL_PRIORITY_CLASS)
        except (OSError, AttributeError, ValueError):
            pass

else:
    import fcntl

    _POSIX_BUSY = (errno.EAGAIN, errno.EACCES, getattr(errno, "EWOULDBLOCK", errno.EAGAIN))

    def _lock_ex_state(fd):
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
            return _LOCK_OK
        except OSError as e:
            return _LOCK_BUSY if e.errno in _POSIX_BUSY else _LOCK_UNSUPPORTED

    def _lock_sh_state(fd):
        try:
            fcntl.flock(fd, fcntl.LOCK_SH | fcntl.LOCK_NB)
            return _LOCK_OK
        except OSError as e:
            return _LOCK_BUSY if e.errno in _POSIX_BUSY else _LOCK_UNSUPPORTED

    def lock_ex(fd):
        """Exclusive non-blocking flock (matches Rust File::try_lock on Unix)."""
        return _lock_ex_state(fd) == _LOCK_OK

    def lock_sh(fd):
        """Shared non-blocking flock (matches Rust File::try_lock_shared on Unix)."""
        return _lock_sh_state(fd) == _LOCK_OK

    def unlock(fd):
        try:
            fcntl.flock(fd, fcntl.LOCK_UN)
        except OSError:
            pass

    def set_priority(proc, play):
        """Unix processes inherit priority / check KILN_COOK_PLAY at start; unprivileged nice cannot be lowered."""
        _ = (proc, play)

_DEFAULT_LOCK_EX = lock_ex
_DEFAULT_LOCK_SH = lock_sh


def _lock_sh_retry(fd, tries=20, delay=0.005):
    """Shared lock with brief retries so a 5 us concurrent probe does not defeat PlayHold or set_waiting."""
    for attempt in range(tries):
        if attempt > 0:
            time.sleep(delay)
        if lock_sh is _DEFAULT_LOCK_SH:
            st = _lock_sh_state(fd)
            if st == _LOCK_OK:
                return True
            if st == _LOCK_UNSUPPORTED:
                return False
        elif lock_sh(fd):
            return True
    return False


def default_folder(path=None):
    """The user's shared places directory (or `KILN_COOK_PLACES` when set)."""
    if path is not None:
        return Path(path)
    override = os.environ.get(ENV_DIR, "").strip()
    if override:
        return Path(override)
    user = os.getuid() if hasattr(os, "getuid") else ""
    return Path(tempfile.gettempdir()) / f"kiln-cook-slots{user}"


def _prepare_dir(dir_path):
    """Ensures `dir_path` exists and belongs to this user (never follows a symlink)."""
    try:
        dir_path.mkdir(mode=0o700, exist_ok=True)
        st = os.lstat(dir_path)
        if dir_path.is_symlink() or (hasattr(os, "getuid") and st.st_uid != os.getuid()):
            return False
        if hasattr(os, "chmod") and hasattr(os, "getuid"):
            try:
                os.chmod(dir_path, 0o700)
            except OSError:
                pass
        return True
    except OSError:
        return False


def _open_lock(path):
    try:
        return os.open(path, os.O_RDWR | os.O_CREAT | getattr(os, "O_NOFOLLOW", 0), 0o600)
    except OSError:
        return None


def _open_lock_existing(path):
    try:
        return os.open(path, os.O_RDWR | getattr(os, "O_NOFOLLOW", 0))
    except OSError:
        return None


def _is_shared_held(path):
    """True when another process holds a shared lock on `path`. Retries briefly so two readers probing at the same
    millisecond do not mistake each other for a holder (the same rule as kiln-manage::give_way::is_wanted). Never
    creates `path` when probing and treats unsupported locking (e.g. network drives returning ENOSYS) as not held."""
    p = Path(path)
    if not p.exists():
        return False
    fd = _open_lock_existing(p)
    if fd is None:
        return False
    try:
        for look in range(4):
            if look > 0:
                time.sleep(0.005)
            st = _lock_ex_state(fd) if lock_ex is _DEFAULT_LOCK_EX else (_LOCK_OK if lock_ex(fd) else _LOCK_BUSY)
            if st == _LOCK_OK:
                unlock(fd)
                return False
            if st == _LOCK_UNSUPPORTED:
                return False
        return True
    finally:
        os.close(fd)


def is_play(folder=None):
    """True while Play holds the `play` lock file beside the places."""
    dir_path = default_folder(folder)
    if not dir_path.is_dir() or dir_path.is_symlink():
        return False
    return _is_shared_held(dir_path / "play")


class PlayHold:
    """Holds the shared `play` lock file until released (or process exit)."""

    def __init__(self, folder=None):
        self.folder = default_folder(folder)
        self.fd = None
        if _prepare_dir(self.folder):
            fd = _open_lock(self.folder / "play")
            if fd is not None:
                if _lock_sh_retry(fd):
                    self.fd = fd
                else:
                    os.close(fd)

    def release(self):
        if self.fd is not None:
            try:
                os.close(self.fd)
            except OSError:
                pass
            self.fd = None

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.release()


# ---------------------------------------------------------------------------------------------------- host metrics ----

def _read_text(file):
    try:
        with open(file, encoding="ascii") as f:
            return f.read()
    except (OSError, ValueError):
        return ""


def _parse_int(text):
    try:
        return int(text)
    except ValueError:
        return None


def _groups(controller, root="/sys/fs/cgroup", of="/proc/self/cgroup"):
    out = []
    for line in _read_text(of).splitlines():
        _, _, rest = line.partition(":")
        names, _, path = rest.partition(":")
        if names and controller not in names.split(","):
            continue
        at = PurePosixPath(path.lstrip("/"))
        out += [Path(root, controller if names else "", x) for x in (at, *at.parents)]
    return out


def _group_memory(groups):
    out = []
    for g in groups:
        limits = [x for x in (_parse_int(_read_text(g / f)) for f in ("memory.max", "memory.high", "memory.limit_in_bytes")) if x is not None]
        used = _parse_int(_read_text(g / "memory.current") or _read_text(g / "memory.usage_in_bytes"))
        if limits and used is not None:
            stat = dict(x.split(" ", 1) for x in _read_text(g / "memory.stat").splitlines() if " " in x)
            files = (_parse_int(stat.get("inactive_file", "0")) or 0) + (_parse_int(stat.get("active_file", "0")) or 0)
            out.append(max(0, min(limits) - max(0, used - files)))
    return min(out, default=None)


def _darwin_free_memory():
    """Free + inactive (reclaimable) bytes on macOS via host_statistics64(HOST_VM_INFO64)."""
    try:
        libc = ctypes.CDLL("/usr/lib/libSystem.B.dylib")
        page = os.sysconf("SC_PAGE_SIZE")

        class _VmStat64(ctypes.Structure):
            _fields_ = [
                ("free_count", ctypes.c_uint32),
                ("active_count", ctypes.c_uint32),
                ("inactive_count", ctypes.c_uint32),
                ("wire_count", ctypes.c_uint32),
                ("zero_fill_count", ctypes.c_uint64),
                ("reactivations", ctypes.c_uint64),
                ("pageins", ctypes.c_uint64),
                ("pageouts", ctypes.c_uint64),
                ("faults", ctypes.c_uint64),
                ("cow_faults", ctypes.c_uint64),
                ("lookups", ctypes.c_uint64),
                ("hits", ctypes.c_uint64),
                ("purges", ctypes.c_uint64),
                ("purgeable_count", ctypes.c_uint32),
                ("speculative_count", ctypes.c_uint32),
                ("decompressions", ctypes.c_uint64),
                ("compressions", ctypes.c_uint64),
                ("swapins", ctypes.c_uint64),
                ("swapouts", ctypes.c_uint64),
                ("compressor_page_count", ctypes.c_uint32),
                ("throttled_count", ctypes.c_uint32),
                ("external_page_count", ctypes.c_uint32),
                ("internal_page_count", ctypes.c_uint32),
                ("total_uncompressed_pages_in_compressor", ctypes.c_uint64),
            ]

        libc.mach_host_self.restype = ctypes.c_uint32
        host = libc.mach_host_self()
        info = _VmStat64()
        count = ctypes.c_uint32(ctypes.sizeof(info) // 4)
        HOST_VM_INFO64 = 4
        if libc.host_statistics64(host, HOST_VM_INFO64, ctypes.byref(info), ctypes.byref(count)) == 0:
            avail_pages = int(info.free_count) + int(info.inactive_count)
            return avail_pages * int(page)
    except (OSError, AttributeError, ValueError):
        pass
    return _parse_vm_stat(_run_vm_stat())


def _run_vm_stat():
    try:
        out = subprocess.run(["vm_stat"], capture_output=True, text=True, timeout=2)
        return out.stdout if out.returncode == 0 else ""
    except (OSError, subprocess.SubprocessError):
        return ""


def _parse_vm_stat(text):
    """Fallback parser for macOS `vm_stat` output (unit-tested on all platforms)."""
    if not text:
        return None
    page = 4096
    pages = 0
    found = False
    for line in text.splitlines():
        if "page size of" in line:
            parts = line.split("page size of", 1)[1].split()
            if parts and parts[0].isdigit():
                page = int(parts[0])
        elif line.startswith(("Pages free:", "Pages inactive:")):
            val = line.split(":", 1)[1].strip().rstrip(".")
            if val.isdigit():
                pages += int(val)
                found = True
    return pages * page if found else None


def free_memory():
    """Available bytes a cook may take without swapping, on Windows, Linux (respecting cgroups), and macOS."""
    try:
        if os.name == "nt":
            class Status(ctypes.Structure):
                _fields_ = [("length", ctypes.c_uint32), ("load", ctypes.c_uint32)] + [(n, ctypes.c_uint64) for n in
                            ("total", "available", "total_page", "available_page", "total_virtual", "available_virtual", "available_extended")]
            s = Status(length=ctypes.sizeof(Status))
            if not ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(s)):
                return None
            return min(s.available, s.available_page)
        if sys.platform == "darwin":
            return _darwin_free_memory()
        with open("/proc/meminfo", encoding="ascii") as f:
            for line in f:
                if line.startswith("MemAvailable:"):
                    free = int(line.split()[1]) * 1024
                    allowed = _group_memory(_groups("memory"))
                    return free if allowed is None else min(free, allowed)
    except (OSError, ValueError, AttributeError, ImportError):
        pass
    return None


def _parse_proc_stat_other_busy(text):
    """Linux `/proc/stat` first line -> `(non_nice_busy, total)`. Background cooks run at nice 19, so their user CPU
    lands in `nice` and does not count as another game."""
    for line in text.splitlines():
        if line.startswith("cpu "):
            vals = [int(x) for x in line.split()[1:] if x.isdigit()]
            if len(vals) >= 4:
                user, nice, system, idle = vals[0], vals[1], vals[2], vals[3]
                iowait = vals[4] if len(vals) > 4 else 0
                irq = vals[5] if len(vals) > 5 else 0
                softirq = vals[6] if len(vals) > 6 else 0
                steal = vals[7] if len(vals) > 7 else 0
                total = user + nice + system + idle + iowait + irq + softirq + steal
                other_busy = user + system + irq + softirq + steal
                return float(other_busy), float(total)
    return None


def _win_low_priority_cpu():
    """Windows snapshot: `(system_filetime, {(pid, creation_ft): kernel+user ticks})` for BELOW_NORMAL / IDLE procs."""
    if os.name != "nt":
        return 0, {}
    try:
        k32 = ctypes.windll.kernel32
        TH32CS_SNAPPROCESS = 0x00000002
        PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
        IDLE_PRIORITY_CLASS = 0x00000040
        BELOW_NORMAL_PRIORITY_CLASS = 0x00004000
        INVALID_HANDLE_VALUE = ctypes.c_void_p(-1).value

        class _FileTime(ctypes.Structure):
            _fields_ = [("low", ctypes.c_uint32), ("high", ctypes.c_uint32)]

        class _ProcEntry(ctypes.Structure):
            _fields_ = [
                ("dwSize", ctypes.c_uint32),
                ("cntUsage", ctypes.c_uint32),
                ("th32ProcessID", ctypes.c_uint32),
                ("th32DefaultHeapID", ctypes.c_void_p),
                ("th32ModuleID", ctypes.c_uint32),
                ("cntThreads", ctypes.c_uint32),
                ("th32ParentProcessID", ctypes.c_uint32),
                ("pcPriClassBase", ctypes.c_long),
                ("dwFlags", ctypes.c_uint32),
                ("szExeFile", ctypes.c_wchar * 260),
            ]

        ft = lambda x: (x.high << 32) | x.low  # noqa: E731
        now_ft = _FileTime()
        k32.GetSystemTimeAsFileTime(ctypes.byref(now_ft))
        k32.CreateToolhelp32Snapshot.restype = ctypes.c_void_p
        k32.OpenProcess.restype = ctypes.c_void_p
        k32.GetPriorityClass.argtypes = [ctypes.c_void_p]
        k32.GetProcessTimes.argtypes = [ctypes.c_void_p, ctypes.POINTER(_FileTime), ctypes.POINTER(_FileTime), ctypes.POINTER(_FileTime), ctypes.POINTER(_FileTime)]
        k32.CloseHandle.argtypes = [ctypes.c_void_p]
        snap = k32.CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0)
        if not snap or snap == INVALID_HANDLE_VALUE:
            return ft(now_ft), {}
        out = {}
        try:
            entry = _ProcEntry(dwSize=ctypes.sizeof(_ProcEntry))
            more = bool(k32.Process32FirstW(ctypes.c_void_p(snap), ctypes.byref(entry)))
            while more:
                pid = int(entry.th32ProcessID)
                if pid:
                    h = k32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid)
                    if h:
                        try:
                            prio = k32.GetPriorityClass(ctypes.c_void_p(h))
                            if prio in (BELOW_NORMAL_PRIORITY_CLASS, IDLE_PRIORITY_CLASS):
                                cr, ex, kt, ut = _FileTime(), _FileTime(), _FileTime(), _FileTime()
                                if k32.GetProcessTimes(ctypes.c_void_p(h), ctypes.byref(cr), ctypes.byref(ex), ctypes.byref(kt), ctypes.byref(ut)):
                                    out[(pid, ft(cr))] = ft(kt) + ft(ut)
                        finally:
                            k32.CloseHandle(ctypes.c_void_p(h))
                more = bool(k32.Process32NextW(ctypes.c_void_p(snap), ctypes.byref(entry)))
        finally:
            k32.CloseHandle(ctypes.c_void_p(snap))
        return ft(now_ft), out
    except (OSError, AttributeError, ValueError):
        return 0, {}


def _delta_low_priority(prev_map, prev_ft, cur_map):
    """Delta CPU ticks spent by low-priority processes between two Windows snapshots."""
    total = 0
    for key, ticks in cur_map.items():
        if key in prev_map:
            total += max(0, ticks - prev_map[key])
        elif key[1] >= prev_ft:
            total += ticks
    return total


def _read_cpu_sample():
    """`(other_busy_ticks, total_ticks)` for the machine, excluding background cooks where the OS reports nice time."""
    try:
        if os.name == "nt":
            class _FileTime(ctypes.Structure):
                _fields_ = [("low", ctypes.c_uint32), ("high", ctypes.c_uint32)]
            idle, kernel, user = _FileTime(), _FileTime(), _FileTime()
            if not ctypes.windll.kernel32.GetSystemTimes(ctypes.byref(idle), ctypes.byref(kernel), ctypes.byref(user)):
                return None
            ft = lambda x: (x.high << 32) | x.low  # noqa: E731
            total = ft(kernel) + ft(user)
            busy = max(0, total - ft(idle))
            return float(busy), float(total)
        if sys.platform == "darwin":
            libc = ctypes.CDLL("/usr/lib/libSystem.B.dylib")
            libc.mach_host_self.restype = ctypes.c_uint32
            host = libc.mach_host_self()
            ticks = (ctypes.c_uint32 * 4)()
            count = ctypes.c_uint32(4)
            HOST_CPU_LOAD_INFO = 3
            if libc.host_statistics(host, HOST_CPU_LOAD_INFO, ctypes.byref(ticks), ctypes.byref(count)) == 0:
                user, system, idle, nice = int(ticks[0]), int(ticks[1]), int(ticks[2]), int(ticks[3])
                return float(user + system), float(user + system + idle + nice)
            return None
        return _parse_proc_stat_other_busy(_read_text("/proc/stat"))
    except (OSError, ValueError, AttributeError):
        return None


class BusyMeter:
    """Detects whether the machine is more than half busy without background cooks (e.g., another game running)."""

    def __init__(self, sample_fn=None, limit=BUSY_LIMIT, every=SAMPLE_EVERY, now=None):
        self._sample = sample_fn or _read_cpu_sample
        self._use_win_low = sample_fn is None and os.name == "nt"
        self.limit = limit
        self.every = every
        self._prev = self._sample()
        self._win_ft, self._win_low = _win_low_priority_cpu() if self._use_win_low else (0, {})
        self._at = time.monotonic() if now is None else now
        self._busy = False

    def busy(self, now=None):
        now = time.monotonic() if now is None else now
        if self.every > 0 and now - self._at < self.every:
            return self._busy
        cur = self._sample()
        cur_ft, cur_low = _win_low_priority_cpu() if self._use_win_low else (0, {})
        self._at = now
        if cur is not None and self._prev is not None:
            db = cur[0] - self._prev[0]
            dt = cur[1] - self._prev[1]
            if self._use_win_low:
                db = max(0.0, db - float(_delta_low_priority(self._win_low, self._win_ft, cur_low)))
            if dt > 0:
                self._busy = (db / dt) > self.limit
        if cur is not None:
            self._prev = cur
        if self._use_win_low:
            self._win_ft, self._win_low = cur_ft, cur_low
        return self._busy


def cap_for(total_threads, play, other_game_busy):
    """Maximum places across all cooks on this machine for the current situation."""
    t = max(1, int(total_threads))
    if play:
        return max(1, t - 1)
    half = max(1, t // 2)
    return min(OTHER_GAME_MAX, half) if other_game_busy else half


def target_threads(folder=None, threads_fn=None):
    """Target concurrency for sizing chunks (all - 1 at Play, else half)."""
    if threads_fn is None:
        from . import pool
        threads_fn = pool.threads
    return cap_for(threads_fn(), is_play(folder), False)


# ---------------------------------------------------------------------------------------------------- dynamic places ----

class Places:
    """Dynamic place manager for one cook's Farm: asks again between pieces, yields when a peer waits or the cap drops,
    and expands when Play starts or peers finish. Every lock is held by an OS file descriptor, so a dead process leaves
    nothing taken."""

    def __init__(self, folder=None, each=PER_HELPER, min_each=PER_HELPER, reserve=RESERVE, threads_fn=None, free_memory_fn=None, busy_fn=None,
                 alongside=None):
        self.folder = default_folder(folder)
        self.each = max(each, min_each)
        self.reserve = reserve
        self._alongside = alongside
        self._threads_fn = threads_fn
        self._free_memory_fn = free_memory_fn
        self._meter = None if busy_fn is not None else BusyMeter()
        self._busy_fn = busy_fn
        self._lock = threading.Lock()
        self.held = {}  # fd -> slot index (negative keys for fallback when lock dir is unusable)
        self._fallback_next = -1
        self._farm_fd = None
        self._farm_idx = None
        self._wait_fd = None
        self._play_cached = False
        self._play_at = -1.0
        self._last_yield = 0.0
        self._yielding_fds = set()
        self._closed = False
        self._register_peer()

    def _threads(self):
        if self._threads_fn is not None:
            return self._threads_fn()
        from . import pool
        return pool.threads()

    def _free_memory(self):
        if self._free_memory_fn is not None:
            return self._free_memory_fn()
        from . import pool
        return pool.free_memory()

    def _register_peer(self):
        if not _prepare_dir(self.folder):
            return
        limit = max(MAX_PEERS, self._threads())
        for i in range(limit):
            fd = _open_lock(self.folder / f"peer{i}")
            if fd is None:
                return
            st = _lock_ex_state(fd) if lock_ex is _DEFAULT_LOCK_EX else (_LOCK_OK if lock_ex(fd) else _LOCK_BUSY)
            if st == _LOCK_OK:
                self._farm_fd = fd
                self._farm_idx = i
                return
            os.close(fd)
            if st == _LOCK_UNSUPPORTED:
                return

    def _active_peers_locked(self):
        """Counts active peers holding `peer0..peerN` locks (at least 1 for ourselves), skipping our own peer file."""
        if not self.folder.is_dir() or self.folder.is_symlink():
            return 1
        count = 1 if self._farm_fd is not None else 0
        limit = max(MAX_PEERS, self._threads())
        for i in range(limit):
            if i == self._farm_idx:
                continue
            p = self.folder / f"peer{i}"
            if not p.exists():
                continue
            fd = _open_lock_existing(p)
            if fd is None:
                continue
            try:
                st = _lock_ex_state(fd) if lock_ex is _DEFAULT_LOCK_EX else (_LOCK_OK if lock_ex(fd) else _LOCK_BUSY)
                if st == _LOCK_OK:
                    unlock(fd)
                elif st == _LOCK_BUSY:
                    count += 1
                else:
                    break
            finally:
                os.close(fd)
        return max(1, count)

    def active_peers(self):
        with self._lock:
            return self._active_peers_locked()

    def is_play(self, force=False):
        now = time.monotonic()
        with self._lock:
            if force or now - self._play_at >= PLAY_CHECK_EVERY:
                self._play_cached = is_play(self.folder)
                self._play_at = now
            return self._play_cached

    def other_game_busy(self):
        if self.is_play():
            return False
        if self._busy_fn is not None:
            return bool(self._busy_fn())
        return self._meter.busy()

    def cap(self, force_play=False):
        play = self.is_play(force=force_play)
        busy = False if play else (bool(self._busy_fn()) if self._busy_fn is not None else self._meter.busy())
        return cap_for(self._threads(), play, busy)

    def _workers(self, cap):
        # In mixed batches the cook itself runs one model while its helpers run the others.
        # Restrict how many extra workers we take, without hiding any slot index from the search.
        return cap if self._alongside is None else max(0, min(self._alongside or cap, cap) - 1)

    def fair_share(self, force_play=False):
        c = self._workers(self.cap(force_play=force_play))
        with self._lock:
            peers = self._active_peers_locked()
        return max(1, c // max(1, peers))

    def _memory_slots(self, pending_warmup=0):
        free = self._free_memory()
        if free is None:
            return 0
        fit = max(0, int((free - self.reserve) // self.each))
        return max(0, fit - max(0, pending_warmup))

    def set_waiting(self, waiting):
        with self._lock:
            if self._closed:
                waiting = False
            if waiting:
                if self._wait_fd is None and _prepare_dir(self.folder):
                    fd = _open_lock(self.folder / "wait")
                    if fd is not None:
                        if _lock_sh_retry(fd):
                            self._wait_fd = fd
                        else:
                            os.close(fd)
            elif self._wait_fd is not None:
                try:
                    os.close(self._wait_fd)
                except OSError:
                    pass
                self._wait_fd = None

    def _someone_waiting_locked(self):
        if self._wait_fd is not None:
            return False
        if not self.folder.is_dir() or self.folder.is_symlink():
            return False
        return _is_shared_held(self.folder / "wait")

    def take_more(self, want_total, pending_warmup=0, force_play=False):
        """Acquires additional places up to `min(want_total, cap)` and current free memory. Returns newly acquired fds."""
        cap = self.cap(force_play=force_play)
        with self._lock:
            if self._closed:
                return []
            have = len(self.held) - len(self._yielding_fds)
            need = min(want_total, self._workers(cap)) - have
            if need <= 0:
                return []
            mem_room = self._memory_slots(pending_warmup=pending_warmup)
            if mem_room <= 0:
                return []
            ask = min(need, mem_room)
            taken = []
            if not _prepare_dir(self.folder):
                if os.environ.get("KILN_SERVER_COOK") == "1":
                    return []
                for _ in range(ask):
                    tok = self._fallback_next
                    self._fallback_next -= 1
                    self.held[tok] = -1
                    taken.append(tok)
                return taken
            held_indices = set(self.held.values())
            for i in range(cap):
                if len(taken) >= ask:
                    break
                if i in held_indices:
                    continue
                fd = _open_lock(self.folder / f"slot{i}")
                if fd is None:
                    continue
                st = _lock_ex_state(fd) if lock_ex is _DEFAULT_LOCK_EX else (_LOCK_OK if lock_ex(fd) else _LOCK_BUSY)
                if st == _LOCK_OK:
                    self.held[fd] = i
                    held_indices.add(i)
                    taken.append(fd)
                elif st == _LOCK_UNSUPPORTED:
                    os.close(fd)
                    if os.environ.get("KILN_SERVER_COOK") == "1":
                        break
                    for _ in range(ask - len(taken)):
                        tok = self._fallback_next
                        self._fallback_next -= 1
                        self.held[tok] = -1
                        taken.append(tok)
                    break
                else:
                    os.close(fd)
            return taken

    def release_one(self, fd):
        """Releases one place previously returned by `take_more`."""
        with self._lock:
            self.held.pop(fd, None)
            self._yielding_fds.discard(fd)
        if fd is not None and fd >= 0:
            try:
                os.close(fd)
            except OSError:
                pass

    def should_yield(self, fd, todo_len):
        """Called by a helper driver between two pieces. True means this helper should exit and give its place back."""
        if todo_len <= 0:
            return True
        play = self.is_play()
        busy = False if play else (bool(self._busy_fn()) if self._busy_fn is not None else self._meter.busy())
        cap = self._workers(cap_for(self._threads(), play, busy))
        free = None if play else self._free_memory()
        now = time.monotonic()
        with self._lock:
            if self._closed:
                return True
            if fd in self._yielding_fds:
                return True
            effective = len(self.held) - len(self._yielding_fds)
            # Background memory pressure: yield helpers before pushing the machine into swap.
            if not play and free is not None and free < self.reserve and effective > 0:
                self._yielding_fds.add(fd)
                return True
            # Cap shrank (another game started, or Play ended): give back excess places down to cap.
            if effective > cap and effective > 0:
                self._yielding_fds.add(fd)
                return True
            # Another cook/farm is waiting for a place: give back one at a time down to our fair share.
            if effective > 1 and now - self._last_yield >= YIELD_GAP and self._someone_waiting_locked():
                peers = max(2, self._active_peers_locked())
                fair = max(1, cap // peers)
                if effective > fair:
                    self._last_yield = now
                    self._yielding_fds.add(fd)
                    return True
            return False

    def held_count(self):
        with self._lock:
            return len(self.held)

    def close(self):
        """Releases every held place, peer registration, and wait lock."""
        with self._lock:
            self._closed = True
            fds = [fd for fd in self.held if fd >= 0]
            self.held.clear()
            self._yielding_fds.clear()
            extra = [fd for fd in (self._wait_fd, self._farm_fd) if fd is not None]
            self._wait_fd = None
            self._farm_fd = None
            self._farm_idx = None
        for fd in fds + extra:
            try:
                os.close(fd)
            except OSError:
                pass
